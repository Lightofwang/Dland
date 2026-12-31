//! Master audio volume monitor & active audio output device enumeration (WASAPI / Core Audio).

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

#[derive(Debug, Clone, PartialEq)]
pub struct VolumeSnapshot {
    /// Normalized scalar volume in `0.0..=1.0`.
    pub level: f32,
    pub muted: bool,
    pub device_name: String,
    pub is_headphone: bool,
}

impl Default for VolumeSnapshot {
    fn default() -> Self {
        Self {
            level: 0.5,
            muted: false,
            device_name: String::new(),
            is_headphone: false,
        }
    }
}

impl VolumeSnapshot {
    pub fn percent(&self) -> u8 {
        if self.muted {
            0
        } else {
            (self.level.clamp(0.0, 1.0) * 100.0).round() as u8
        }
    }

    pub fn glyph(&self) -> &'static str {
        if self.muted || self.percent() == 0 {
            "\u{E74F}" // Mute
        } else if self.percent() < 34 {
            "\u{E993}" // Volume1
        } else if self.percent() < 67 {
            "\u{E994}" // Volume2
        } else {
            "\u{E995}" // Volume3
        }
    }
}

/// Active audio render endpoint descriptor for output device display/switching.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AudioOutputDevice {
    pub id: String,
    pub name: String,
    pub is_default: bool,
    pub is_headphone: bool,
}

/// Heuristic detecting headphone/earbud/Bluetooth headset audio endpoints (used to select
/// `lyric_offset_headphone_ms` automatically without needing any AirPods code).
pub fn is_headphone_device_name(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower.contains("headphone")
        || lower.contains("headset")
        || lower.contains("earbud")
        || lower.contains("earphone")
        || lower.contains("bluetooth")
        || lower.contains("hands-free")
        || name.contains("耳机")
        || name.contains("头戴")
        || name.contains("蓝牙")
}

pub struct VolumeProvider {
    running: bool,
    last: Option<VolumeSnapshot>,
    active: Option<IslandActivity>,
}

impl Default for VolumeProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl VolumeProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            last: None,
            active: None,
        }
    }

    pub fn snapshot(&self) -> Option<&VolumeSnapshot> {
        self.last.as_ref()
    }

    /// Updates with a new volume reading; emits a transient pill activity whenever volume
    /// changes by >= 1% or mute flips.
    pub fn update_sample(
        &mut self,
        snap: VolumeSnapshot,
        lang: UiLanguage,
    ) -> Option<IslandActivity> {
        let changed = match &self.last {
            None => false,
            Some(prev) => {
                prev.muted != snap.muted
                    || (prev.level - snap.level).abs() >= 0.008
                    || (!prev.device_name.is_empty()
                        && !snap.device_name.is_empty()
                        && prev.device_name != snap.device_name)
            }
        };
        let act = if changed {
            let pct = snap.percent();
            let title = if snap.muted {
                match lang {
                    UiLanguage::Zh => "已静音".into(),
                    UiLanguage::En => "Muted".into(),
                }
            } else {
                match lang {
                    UiLanguage::Zh => format!("音量 {pct}%"),
                    UiLanguage::En => format!("Volume {pct}%"),
                }
            };
            let mut a = IslandActivity::new("volume:hud", "volume", title);
            a.priority = ActivityPriority::High;
            a.glyph = snap.glyph().to_string();
            if !snap.device_name.is_empty() {
                a.subtitle = Some(snap.device_name.clone());
            }
            a.progress = Some(if snap.muted {
                0.0
            } else {
                f64::from(snap.level.clamp(0.0, 1.0))
            });
            a.wants_main_slot = true;
            a.auto_dismiss_after_ms = Some(1_800);
            self.active = Some(a.clone());
            Some(a)
        } else {
            None
        };
        self.last = Some(snap);
        act
    }
}

impl IslandProvider for VolumeProvider {
    fn id(&self) -> &'static str {
        "volume"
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
    use windows::Win32::Devices::FunctionDiscovery::PKEY_Device_FriendlyName;
    use windows::Win32::Media::Audio::Endpoints::IAudioEndpointVolume;
    use windows::Win32::Media::Audio::{
        DEVICE_STATE_ACTIVE, IMMDevice, IMMDeviceEnumerator, MMDeviceEnumerator, eConsole, eRender,
    };
    use windows::Win32::System::Com::StructuredStorage::PropVariantToStringAlloc;
    use windows::Win32::System::Com::{
        CLSCTX_ALL, CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance,
        CoInitializeEx, CoTaskMemFree, CoUninitialize, STGM_READ,
    };

    use super::{AudioOutputDevice, VolumeSnapshot, is_headphone_device_name};

    struct ComSta(bool);
    impl ComSta {
        fn enter() -> Self {
            Self(unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }.is_ok())
        }
    }
    impl Drop for ComSta {
        fn drop(&mut self) {
            if self.0 {
                unsafe { CoUninitialize() };
            }
        }
    }

    fn device_friendly_name(dev: &IMMDevice) -> String {
        let Ok(store) = (unsafe { dev.OpenPropertyStore(STGM_READ) }) else {
            return String::new();
        };
        let Ok(prop) = (unsafe { store.GetValue(&PKEY_Device_FriendlyName) }) else {
            return String::new();
        };
        let Ok(pwstr) = (unsafe { PropVariantToStringAlloc(&prop) }) else {
            return String::new();
        };
        let s = unsafe { pwstr.to_string() }.unwrap_or_default();
        unsafe { CoTaskMemFree(Some(pwstr.0.cast())) };
        s
    }

    fn device_id_string(dev: &IMMDevice) -> String {
        let Ok(pwstr) = (unsafe { dev.GetId() }) else {
            return String::new();
        };
        let s = unsafe { pwstr.to_string() }.unwrap_or_default();
        unsafe { CoTaskMemFree(Some(pwstr.0.cast())) };
        s
    }

    /// Reusable CoreAudio COM session for a thread that has already initialized COM.
    ///
    /// Lazily creates and caches `IMMDeviceEnumerator` along with the most recently sampled
    /// default device metadata across polls/steps, clearing the cached interface and metadata on
    /// failure so subsequent operations recover cleanly.
    pub struct VolumeComSession {
        enumerator: Option<IMMDeviceEnumerator>,
        cached_device_name: String,
        cached_is_headphone: bool,
    }

    impl Default for VolumeComSession {
        fn default() -> Self {
            Self::new()
        }
    }

    impl VolumeComSession {
        pub fn new() -> Self {
            Self {
                enumerator: None,
                cached_device_name: String::new(),
                cached_is_headphone: false,
            }
        }

        fn reset_cache(&mut self) {
            self.enumerator = None;
            self.cached_device_name.clear();
            self.cached_is_headphone = false;
        }

        fn ensure_enumerator(&mut self) -> Option<&IMMDeviceEnumerator> {
            if self.enumerator.is_none() {
                self.enumerator =
                    unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_INPROC_SERVER) }
                        .ok();
            }
            self.enumerator.as_ref()
        }

        /// Reads the current default audio render endpoint's master volume scalar, mute state,
        /// and friendly name using the cached `IMMDeviceEnumerator`.
        pub fn sample_master_volume(&mut self) -> Option<VolumeSnapshot> {
            let device = {
                let enumerator = self.ensure_enumerator()?;
                unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }
            };
            let Ok(device) = device else {
                self.reset_cache();
                return None;
            };
            let endpoint: Result<IAudioEndpointVolume, _> =
                unsafe { device.Activate(CLSCTX_ALL, None) };
            let Ok(endpoint) = endpoint else {
                self.reset_cache();
                return None;
            };
            let Ok(level) = (unsafe { endpoint.GetMasterVolumeLevelScalar() }) else {
                self.reset_cache();
                return None;
            };
            let Ok(muted) = (unsafe { endpoint.GetMute() }) else {
                self.reset_cache();
                return None;
            };
            let muted = muted.as_bool();
            let device_name = device_friendly_name(&device);
            let is_headphone = is_headphone_device_name(&device_name);
            self.cached_device_name = device_name.clone();
            self.cached_is_headphone = is_headphone;
            Some(VolumeSnapshot {
                level: level.clamp(0.0, 1.0),
                muted,
                device_name,
                is_headphone,
            })
        }

        /// Adjusts the default audio render endpoint master volume by `delta` (e.g. `+0.04` /
        /// `-0.04`) using the cached `IMMDeviceEnumerator` and cached device metadata, activating
        /// `IAudioEndpointVolume` only once.
        pub fn step_master_volume(&mut self, delta: f32) -> Option<VolumeSnapshot> {
            let device = {
                let enumerator = self.ensure_enumerator()?;
                unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }
            };
            let Ok(device) = device else {
                self.reset_cache();
                return None;
            };
            let endpoint: Result<IAudioEndpointVolume, _> =
                unsafe { device.Activate(CLSCTX_ALL, None) };
            let Ok(endpoint) = endpoint else {
                self.reset_cache();
                return None;
            };
            let Ok(cur) = (unsafe { endpoint.GetMasterVolumeLevelScalar() }) else {
                self.reset_cache();
                return None;
            };
            let next = (cur + delta).clamp(0.0, 1.0);
            if unsafe { endpoint.SetMasterVolumeLevelScalar(next, std::ptr::null()) }.is_err() {
                self.reset_cache();
                return None;
            }
            let muted = if next > 0.0 {
                if unsafe { endpoint.SetMute(false, std::ptr::null()) }.is_ok() {
                    false
                } else {
                    unsafe { endpoint.GetMute() }.is_ok_and(|b| b.as_bool())
                }
            } else {
                unsafe { endpoint.GetMute() }.is_ok_and(|b| b.as_bool())
            };
            if self.cached_device_name.is_empty() {
                let device_name = device_friendly_name(&device);
                self.cached_is_headphone = is_headphone_device_name(&device_name);
                self.cached_device_name = device_name;
            }
            Some(VolumeSnapshot {
                level: next,
                muted,
                device_name: self.cached_device_name.clone(),
                is_headphone: self.cached_is_headphone,
            })
        }

        /// Lists all active Windows audio output (render) devices using the cached
        /// `IMMDeviceEnumerator`.
        pub fn list_audio_output_devices(&mut self) -> Vec<AudioOutputDevice> {
            let Some(enumerator) = self.ensure_enumerator() else {
                return Vec::new();
            };
            let default_id = unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }
                .ok()
                .map(|d| device_id_string(&d))
                .unwrap_or_default();
            let Ok(collection) =
                (unsafe { enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE) })
            else {
                self.reset_cache();
                return Vec::new();
            };
            let count = unsafe { collection.GetCount() }.unwrap_or(0);
            let mut out = Vec::with_capacity(count as usize);
            for i in 0..count {
                if let Ok(dev) = unsafe { collection.Item(i) } {
                    let id = device_id_string(&dev);
                    let name = device_friendly_name(&dev);
                    if !id.is_empty() && !name.is_empty() {
                        let is_headphone = is_headphone_device_name(&name);
                        out.push(AudioOutputDevice {
                            is_default: id == default_id,
                            id,
                            name,
                            is_headphone,
                        });
                    }
                }
            }
            out
        }
    }

    /// Reads the current default audio render endpoint's master volume scalar, mute state, and name.
    pub fn sample_master_volume() -> Option<VolumeSnapshot> {
        let _com = ComSta::enter();
        VolumeComSession::new().sample_master_volume()
    }

    /// Adjusts the default render endpoint master volume by `delta` (e.g. `+0.05` / `-0.05`).
    pub fn step_master_volume(delta: f32) -> Option<VolumeSnapshot> {
        let _com = ComSta::enter();
        VolumeComSession::new().step_master_volume(delta)
    }

    /// Toggles mute on the default audio render endpoint.
    pub fn toggle_mute() -> Option<VolumeSnapshot> {
        let _com = ComSta::enter();
        let enumerator: IMMDeviceEnumerator =
            unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_INPROC_SERVER) }.ok()?;
        let device = unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }.ok()?;
        let endpoint: IAudioEndpointVolume = unsafe { device.Activate(CLSCTX_ALL, None) }.ok()?;
        let muted = unsafe { endpoint.GetMute() }.ok()?.as_bool();
        unsafe { endpoint.SetMute(!muted, std::ptr::null()) }.ok()?;
        sample_master_volume()
    }

    /// Lists all active Windows audio output (render) devices with the default endpoint flagged.
    pub fn list_audio_output_devices() -> Vec<AudioOutputDevice> {
        let _com = ComSta::enter();
        VolumeComSession::new().list_audio_output_devices()
    }

    /// Sets the default Windows audio render endpoint via undocumented `IPolicyConfig::SetDefaultEndpoint`
    /// (same safe COM mechanism used by Shima / EarTrumpet / SoundSwitch on Windows 10 & 11).
    pub fn set_default_audio_output(device_id: &str) -> bool {
        use windows::core::{GUID, HRESULT, IUnknown, PCWSTR};

        // CLSID_CPolicyConfigClient = {870af99c-171d-4f9e-af0d-e63df40c2bc9}
        const CLSID_POLICY_CONFIG: GUID = GUID::from_u128(0x870af99c_171d_4f9e_af0d_e63df40c2bc9);
        // IID_IPolicyConfig = {f8679f50-850a-41cf-9c72-430f290290c8}
        const IID_POLICY_CONFIG: GUID = GUID::from_u128(0xf8679f50_850a_41cf_9c72_430f290290c8);

        #[repr(C)]
        struct IPolicyConfigVtbl {
            // IUnknown (0..2) + 10 IPolicyConfig methods before SetDefaultEndpoint (index 13)
            query_interface: usize,
            add_ref: usize,
            release: usize,
            _methods: [usize; 10],
            set_default_endpoint:
                unsafe extern "system" fn(*mut std::ffi::c_void, PCWSTR, u32) -> HRESULT,
        }

        let _com = ComSta::enter();
        let Ok(unk): Result<IUnknown, _> =
            (unsafe { CoCreateInstance(&CLSID_POLICY_CONFIG, None, CLSCTX_ALL) })
        else {
            return false;
        };
        let mut raw_cfg: *mut std::ffi::c_void = std::ptr::null_mut();
        let qi_hr = unsafe {
            let vtbl = *(windows::core::Interface::as_raw(&unk) as *const *const usize);
            let qi: unsafe extern "system" fn(
                *mut std::ffi::c_void,
                *const GUID,
                *mut *mut std::ffi::c_void,
            ) -> HRESULT = std::mem::transmute(*vtbl);
            qi(
                windows::core::Interface::as_raw(&unk),
                &IID_POLICY_CONFIG,
                &mut raw_cfg,
            )
        };
        if qi_hr.is_err() || raw_cfg.is_null() {
            return false;
        }
        let wide: Vec<u16> = device_id.encode_utf16().chain(std::iter::once(0)).collect();
        unsafe {
            let vtbl = &**(raw_cfg as *const *const IPolicyConfigVtbl);
            // Set for eConsole (0), eMultimedia (1), and eCommunications (2).
            let r0 = (vtbl.set_default_endpoint)(raw_cfg, PCWSTR(wide.as_ptr()), 0);
            let _ = (vtbl.set_default_endpoint)(raw_cfg, PCWSTR(wide.as_ptr()), 1);
            let _ = (vtbl.set_default_endpoint)(raw_cfg, PCWSTR(wide.as_ptr()), 2);
            let ok = r0.is_ok();
            let release: unsafe extern "system" fn(*mut std::ffi::c_void) -> u32 =
                std::mem::transmute(vtbl.release);
            release(raw_cfg);
            ok
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn volume_provider_emits_hud_on_change_and_detects_headphones() {
        let mut prov = VolumeProvider::new();
        prov.start();
        let s0 = VolumeSnapshot {
            level: 0.40,
            muted: false,
            device_name: "Speakers (Realtek)".into(),
            is_headphone: false,
        };
        assert!(prov.update_sample(s0.clone(), UiLanguage::Zh).is_none());

        let s1 = VolumeSnapshot {
            level: 0.65,
            muted: false,
            device_name: "Speakers (Realtek)".into(),
            is_headphone: false,
        };
        let act = prov.update_sample(s1, UiLanguage::Zh).unwrap();
        assert_eq!(act.title, "音量 65%");
        assert!((act.progress.unwrap() - 0.65).abs() < 1e-3);

        assert!(is_headphone_device_name(
            "Sony WH-1000XM5 Bluetooth Headset"
        ));
        assert!(is_headphone_device_name("蓝牙耳机立体声"));
        assert!(!is_headphone_device_name(
            "Speakers (Realtek High Definition Audio)"
        ));
    }

    #[test]
    fn volume_snapshot_glyph_covers_all_ranges() {
        let muted = VolumeSnapshot {
            level: 0.8,
            muted: true,
            ..Default::default()
        };
        assert_eq!(muted.percent(), 0);
        assert_eq!(muted.glyph(), "\u{E74F}");

        let zero = VolumeSnapshot {
            level: 0.0,
            muted: false,
            ..Default::default()
        };
        assert_eq!(zero.percent(), 0);
        assert_eq!(zero.glyph(), "\u{E74F}");

        let low = VolumeSnapshot {
            level: 0.33,
            muted: false,
            ..Default::default()
        };
        assert_eq!(low.glyph(), "\u{E993}");

        let mid = VolumeSnapshot {
            level: 0.34,
            muted: false,
            ..Default::default()
        };
        assert_eq!(mid.glyph(), "\u{E994}");

        let mid_upper = VolumeSnapshot {
            level: 0.66,
            muted: false,
            ..Default::default()
        };
        assert_eq!(mid_upper.glyph(), "\u{E994}");

        let high = VolumeSnapshot {
            level: 0.67,
            muted: false,
            ..Default::default()
        };
        assert_eq!(high.glyph(), "\u{E995}");
    }

    #[test]
    fn volume_provider_handles_mute_device_switch_and_sub_threshold_changes() {
        let mut prov = VolumeProvider::new();
        prov.start();

        // Initial sample with empty device name seeds state
        let s0 = VolumeSnapshot {
            level: 0.50,
            muted: false,
            device_name: String::new(),
            is_headphone: false,
        };
        assert!(prov.update_sample(s0, UiLanguage::En).is_none());

        // Empty-to-nonempty device name with same level and mute is ignored
        let s1 = VolumeSnapshot {
            level: 0.50,
            muted: false,
            device_name: "Speakers (Realtek)".into(),
            is_headphone: false,
        };
        assert!(prov.update_sample(s1.clone(), UiLanguage::En).is_none());

        // Sub-threshold level change (< 0.008) is ignored
        let sub_threshold = VolumeSnapshot {
            level: 0.505,
            ..s1.clone()
        };
        assert!(prov.update_sample(sub_threshold, UiLanguage::En).is_none());

        // Mute toggle ON emits zero progress and Mute glyph (Zh & En)
        let muted = VolumeSnapshot {
            level: 0.505,
            muted: true,
            ..s1.clone()
        };
        let act_mute = prov.update_sample(muted, UiLanguage::Zh).unwrap();
        assert_eq!(act_mute.title, "已静音");
        assert_eq!(act_mute.glyph, "\u{E74F}");
        assert_eq!(act_mute.progress, Some(0.0));
        assert_eq!(act_mute.subtitle.as_deref(), Some("Speakers (Realtek)"));

        // Mute toggle OFF emits English Volume title and restored progress
        let unmuted = VolumeSnapshot {
            level: 0.505,
            muted: false,
            ..s1.clone()
        };
        let act_unmute = prov.update_sample(unmuted, UiLanguage::En).unwrap();
        assert_eq!(act_unmute.title, "Volume 51%");
        assert!((act_unmute.progress.unwrap() - 0.505).abs() < 1e-3);

        // Switching between two non-empty output devices emits HUD even at same level
        let switched_dev = VolumeSnapshot {
            level: 0.505,
            muted: false,
            device_name: "Sony WH-1000XM5 Headset".into(),
            is_headphone: true,
        };
        let act_dev = prov
            .update_sample(switched_dev.clone(), UiLanguage::En)
            .unwrap();
        assert_eq!(act_dev.title, "Volume 51%");
        assert_eq!(act_dev.subtitle.as_deref(), Some("Sony WH-1000XM5 Headset"));

        // Muting in English emits "Muted"
        let muted_en = VolumeSnapshot {
            muted: true,
            ..switched_dev
        };
        let act_mute_en = prov.update_sample(muted_en, UiLanguage::En).unwrap();
        assert_eq!(act_mute_en.title, "Muted");
        assert_eq!(act_mute_en.progress, Some(0.0));
    }
}
