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

/// Event emitted by the CoreAudio background watcher to the UI thread via `PostMessageW`.
#[derive(Debug, Clone, PartialEq)]
pub struct VolumeWatchEvent {
    pub snapshot: VolumeSnapshot,
    pub device_switched: bool,
    pub devices: Option<Vec<AudioOutputDevice>>,
    pub switched_device_name: Option<String>,
}

/// Pure, cross-platform state machine coordinating default-endpoint binding,
/// `IAudioEndpointVolumeCallback` updates, and transient COM error backoff.
#[derive(Debug, Clone, Default)]
pub struct VolumeWatchCoordinator {
    active_device_id: Option<String>,
    device_name: String,
    is_headphone: bool,
    last_snapshot: Option<VolumeSnapshot>,
    consecutive_errors: u32,
}

impl VolumeWatchCoordinator {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn active_device_id(&self) -> Option<&str> {
        self.active_device_id.as_deref()
    }

    /// Returns `true` when `IMMNotificationClient::OnDefaultDeviceChanged` requires
    /// unregistering the previous `IAudioEndpointVolumeCallback` and binding the new endpoint.
    pub fn should_rebind_for_default_change(
        &self,
        is_render_console: bool,
        new_device_id: Option<&str>,
    ) -> bool {
        if !is_render_console {
            return false;
        }
        let next = new_device_id.filter(|s| !s.is_empty());
        match (self.active_device_id.as_deref(), next) {
            (Some(cur), Some(next_id)) => cur != next_id,
            (None, Some(_)) | (Some(_), None) => true,
            (None, None) => false,
        }
    }

    /// Records a successfully bound default render endpoint and emits a `VolumeWatchEvent`.
    pub fn on_endpoint_bound(
        &mut self,
        device_id: String,
        snapshot: VolumeSnapshot,
        devices: Vec<AudioOutputDevice>,
    ) -> VolumeWatchEvent {
        let device_switched = self
            .active_device_id
            .as_deref()
            .is_some_and(|prev| !prev.is_empty() && prev != device_id);
        self.active_device_id = if device_id.is_empty() {
            None
        } else {
            Some(device_id)
        };
        self.device_name = snapshot.device_name.clone();
        self.is_headphone = snapshot.is_headphone;
        self.last_snapshot = Some(snapshot.clone());
        self.consecutive_errors = 0;
        VolumeWatchEvent {
            snapshot,
            device_switched,
            devices: Some(devices),
            switched_device_name: None,
        }
    }

    /// Emits a device-list refresh event (optionally carrying a user-initiated switch notice)
    /// without mutating the active volume/mute snapshot.
    pub fn on_device_list_refreshed(
        &self,
        devices: Vec<AudioOutputDevice>,
        switched_device_name: Option<String>,
    ) -> VolumeWatchEvent {
        let device_switched = switched_device_name.is_some();
        VolumeWatchEvent {
            snapshot: self.last_snapshot.clone().unwrap_or_default(),
            device_switched,
            devices: Some(devices),
            switched_device_name,
        }
    }

    /// Clears active endpoint metadata when no default render endpoint is currently available.
    pub fn on_endpoint_cleared(&mut self) {
        self.active_device_id = None;
        self.device_name.clear();
        self.is_headphone = false;
    }

    /// Applies an `IAudioEndpointVolumeCallback::OnNotify` scalar/mute update using the cached
    /// device metadata (zero COM calls inside the callback).
    pub fn on_volume_notify(&mut self, level: f32, muted: bool) -> Option<VolumeWatchEvent> {
        let clamped = level.clamp(0.0, 1.0);
        if let Some(prev) = &self.last_snapshot
            && prev.muted == muted
            && (prev.level - clamped).abs() < 1e-4
        {
            return None;
        }
        let snapshot = VolumeSnapshot {
            level: clamped,
            muted,
            device_name: self.device_name.clone(),
            is_headphone: self.is_headphone,
        };
        self.last_snapshot = Some(snapshot.clone());
        Some(VolumeWatchEvent {
            snapshot,
            device_switched: false,
            devices: None,
            switched_device_name: None,
        })
    }

    /// Records a transient COM or audio-service error and returns a bounded retry delay in ms.
    pub fn record_error_backoff_ms(&mut self) -> u64 {
        self.consecutive_errors = self.consecutive_errors.saturating_add(1);
        match self.consecutive_errors {
            1 => 500,
            2 => 1_500,
            3 => 3_000,
            _ => 5_000,
        }
    }

    pub fn consecutive_errors(&self) -> u32 {
        self.consecutive_errors
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::mpsc::{self, RecvTimeoutError, Sender};
    use std::sync::{Arc, Mutex};
    use std::thread::{self, JoinHandle};
    use std::time::Duration;

    use windows::Win32::Devices::FunctionDiscovery::PKEY_Device_FriendlyName;
    use windows::Win32::Foundation::{HWND, LPARAM, PROPERTYKEY, WPARAM};
    use windows::Win32::Media::Audio::Endpoints::{
        IAudioEndpointVolume, IAudioEndpointVolumeCallback, IAudioEndpointVolumeCallback_Impl,
    };
    use windows::Win32::Media::Audio::{
        AUDIO_VOLUME_NOTIFICATION_DATA, DEVICE_STATE, DEVICE_STATE_ACTIVE, EDataFlow, ERole,
        IMMDevice, IMMDeviceEnumerator, IMMNotificationClient, IMMNotificationClient_Impl,
        MMDeviceEnumerator, eConsole, eRender,
    };
    use windows::Win32::System::Com::StructuredStorage::PropVariantToStringAlloc;
    use windows::Win32::System::Com::{
        CLSCTX_ALL, CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, COINIT_MULTITHREADED,
        CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, STGM_READ,
    };
    use windows::Win32::UI::WindowsAndMessaging::PostMessageW;
    use windows::core::{PCWSTR, Result as WinResult, implement};

    use super::{
        AudioOutputDevice, VolumeSnapshot, VolumeWatchCoordinator, VolumeWatchEvent,
        is_headphone_device_name,
    };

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

    struct ComMta(bool);
    impl ComMta {
        fn enter() -> Self {
            Self(unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok())
        }
    }
    impl Drop for ComMta {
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

    fn enumerate_output_devices_with(enumerator: &IMMDeviceEnumerator) -> Vec<AudioOutputDevice> {
        let default_id = unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }
            .ok()
            .map(|d| device_id_string(&d))
            .unwrap_or_default();
        let Ok(collection) =
            (unsafe { enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE) })
        else {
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

    enum VolumeWatchCmd {
        VolumeChanged { level: f32, muted: bool },
        DefaultDeviceChanged { new_id: Option<String> },
        DeviceListChanged,
        RefreshDevices,
        SwitchDefaultDevice(String),
        Shutdown,
    }

    #[implement(IAudioEndpointVolumeCallback)]
    struct VolumeCallbackSink {
        tx: Sender<VolumeWatchCmd>,
    }

    impl IAudioEndpointVolumeCallback_Impl for VolumeCallbackSink_Impl {
        fn OnNotify(&self, pnotify: *mut AUDIO_VOLUME_NOTIFICATION_DATA) -> WinResult<()> {
            if !pnotify.is_null() {
                let data = unsafe { &*pnotify };
                let _ = self.tx.send(VolumeWatchCmd::VolumeChanged {
                    level: data.fMasterVolume,
                    muted: data.bMuted.as_bool(),
                });
            }
            Ok(())
        }
    }

    #[implement(IMMNotificationClient)]
    struct DeviceNotificationSink {
        tx: Sender<VolumeWatchCmd>,
    }

    impl IMMNotificationClient_Impl for DeviceNotificationSink_Impl {
        fn OnDeviceStateChanged(
            &self,
            _pwstrdeviceid: &PCWSTR,
            _dwnewstate: DEVICE_STATE,
        ) -> WinResult<()> {
            let _ = self.tx.send(VolumeWatchCmd::DeviceListChanged);
            Ok(())
        }

        fn OnDeviceAdded(&self, _pwstrdeviceid: &PCWSTR) -> WinResult<()> {
            let _ = self.tx.send(VolumeWatchCmd::DeviceListChanged);
            Ok(())
        }

        fn OnDeviceRemoved(&self, _pwstrdeviceid: &PCWSTR) -> WinResult<()> {
            let _ = self.tx.send(VolumeWatchCmd::DeviceListChanged);
            Ok(())
        }

        fn OnDefaultDeviceChanged(
            &self,
            flow: EDataFlow,
            role: ERole,
            pwstrdefaultdeviceid: &PCWSTR,
        ) -> WinResult<()> {
            if flow == eRender && role == eConsole {
                let new_id = if pwstrdefaultdeviceid.is_null() {
                    None
                } else {
                    unsafe { pwstrdefaultdeviceid.to_string() }.ok()
                };
                let _ = self
                    .tx
                    .send(VolumeWatchCmd::DefaultDeviceChanged { new_id });
            }
            Ok(())
        }

        fn OnPropertyValueChanged(
            &self,
            _pwstrdeviceid: &PCWSTR,
            _key: &PROPERTYKEY,
        ) -> WinResult<()> {
            Ok(())
        }
    }

    struct ActiveEndpointSubscription {
        endpoint: IAudioEndpointVolume,
        callback: IAudioEndpointVolumeCallback,
    }

    impl ActiveEndpointSubscription {
        fn unregister(self) {
            unsafe {
                let _ = self.endpoint.UnregisterControlChangeNotify(&self.callback);
            }
        }
    }

    fn publish_volume_event(
        latest: &Arc<Mutex<Option<VolumeWatchEvent>>>,
        hwnd_raw: usize,
        notify_msg: u32,
        ev: VolumeWatchEvent,
    ) {
        if let Ok(mut guard) = latest.lock() {
            // Preserve device_switched, switched notice, and latest device list when coalescing rapid volume ticks.
            let merged = match guard.take() {
                Some(prev) => VolumeWatchEvent {
                    snapshot: ev.snapshot,
                    device_switched: prev.device_switched || ev.device_switched,
                    devices: ev.devices.or(prev.devices),
                    switched_device_name: ev.switched_device_name.or(prev.switched_device_name),
                },
                None => ev,
            };
            *guard = Some(merged);
        }
        let hwnd = HWND(hwnd_raw as *mut _);
        if !hwnd.is_invalid() {
            let _ = unsafe { PostMessageW(Some(hwnd), notify_msg, WPARAM(0), LPARAM(0)) };
        }
    }

    fn bind_default_endpoint(
        enumerator: &IMMDeviceEnumerator,
        tx: &Sender<VolumeWatchCmd>,
        coord: &mut VolumeWatchCoordinator,
        latest: &Arc<Mutex<Option<VolumeWatchEvent>>>,
        hwnd_raw: usize,
        notify_msg: u32,
    ) -> Option<ActiveEndpointSubscription> {
        let device = unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }.ok()?;
        let device_id = device_id_string(&device);
        let endpoint: IAudioEndpointVolume = unsafe { device.Activate(CLSCTX_ALL, None) }.ok()?;
        let callback: IAudioEndpointVolumeCallback = VolumeCallbackSink { tx: tx.clone() }.into();
        unsafe { endpoint.RegisterControlChangeNotify(&callback) }.ok()?;

        let level = unsafe { endpoint.GetMasterVolumeLevelScalar() }.unwrap_or(0.5);
        let muted = unsafe { endpoint.GetMute() }
            .map(|b| b.as_bool())
            .unwrap_or(false);
        let device_name = device_friendly_name(&device);
        let is_headphone = is_headphone_device_name(&device_name);
        let devices = enumerate_output_devices_with(enumerator);

        let snap = VolumeSnapshot {
            level: level.clamp(0.0, 1.0),
            muted,
            device_name,
            is_headphone,
        };
        let ev = coord.on_endpoint_bound(device_id, snap, devices);
        publish_volume_event(latest, hwnd_raw, notify_msg, ev);

        Some(ActiveEndpointSubscription { endpoint, callback })
    }

    /// Event-driven CoreAudio master volume & default render endpoint watcher.
    ///
    /// Runs on a dedicated MTA COM thread with zero steady-state polling. Posts `notify_msg`
    /// to `hwnd` via `PostMessageW` whenever volume, mute, or the default audio device changes.
    pub struct VolumeWatcher {
        tx: Sender<VolumeWatchCmd>,
        latest: Arc<Mutex<Option<VolumeWatchEvent>>>,
        handle: Option<JoinHandle<()>>,
    }

    impl VolumeWatcher {
        pub fn start(hwnd: HWND, notify_msg: u32) -> Self {
            let (tx, rx) = mpsc::channel::<VolumeWatchCmd>();
            let latest = Arc::new(Mutex::new(None));
            let worker_tx = tx.clone();
            let worker_latest = Arc::clone(&latest);
            let hwnd_raw = hwnd.0 as usize;

            let handle = thread::Builder::new()
                .name("dland-volume-watch".into())
                .spawn(move || {
                    let _com = ComMta::enter();
                    let mut coord = VolumeWatchCoordinator::new();
                    let mut enumerator: Option<IMMDeviceEnumerator> = None;
                    let mut dev_cb: Option<IMMNotificationClient> = None;
                    let mut sub: Option<ActiveEndpointSubscription> = None;

                    loop {
                        if enumerator.is_none()
                            && let Ok(en) = unsafe {
                                CoCreateInstance::<_, IMMDeviceEnumerator>(
                                    &MMDeviceEnumerator,
                                    None,
                                    CLSCTX_INPROC_SERVER,
                                )
                            }
                        {
                            let sink: IMMNotificationClient = DeviceNotificationSink {
                                tx: worker_tx.clone(),
                            }
                            .into();
                            if unsafe { en.RegisterEndpointNotificationCallback(&sink) }.is_ok() {
                                sub = bind_default_endpoint(
                                    &en,
                                    &worker_tx,
                                    &mut coord,
                                    &worker_latest,
                                    hwnd_raw,
                                    notify_msg,
                                );
                                enumerator = Some(en);
                                dev_cb = Some(sink);
                            }
                        }

                        let cmd = if enumerator.is_some() {
                            // Registered with MMDeviceEnumerator: sleep indefinitely until OS callback or shutdown.
                            match rx.recv() {
                                Ok(c) => c,
                                Err(_) => break,
                            }
                        } else {
                            // Transient COM/audio-service error: bounded retry backoff.
                            let wait_ms = coord.record_error_backoff_ms();
                            match rx.recv_timeout(Duration::from_millis(wait_ms)) {
                                Ok(c) => c,
                                Err(RecvTimeoutError::Timeout) => continue,
                                Err(RecvTimeoutError::Disconnected) => break,
                            }
                        };

                        match cmd {
                            VolumeWatchCmd::Shutdown => break,
                            VolumeWatchCmd::VolumeChanged { level, muted } => {
                                if let Some(ev) = coord.on_volume_notify(level, muted) {
                                    publish_volume_event(&worker_latest, hwnd_raw, notify_msg, ev);
                                }
                            }
                            VolumeWatchCmd::DefaultDeviceChanged { new_id } => {
                                if coord.should_rebind_for_default_change(true, new_id.as_deref()) {
                                    if let Some(old) = sub.take() {
                                        old.unregister();
                                    }
                                    if let Some(en) = enumerator.as_ref() {
                                        sub = bind_default_endpoint(
                                            en,
                                            &worker_tx,
                                            &mut coord,
                                            &worker_latest,
                                            hwnd_raw,
                                            notify_msg,
                                        );
                                        if sub.is_none() {
                                            coord.on_endpoint_cleared();
                                        }
                                    }
                                }
                            }
                            VolumeWatchCmd::DeviceListChanged => {
                                if let Some(en) = enumerator.as_ref() {
                                    // If we previously had no active endpoint (e.g. audio service restarted
                                    // or all devices were unplugged), attempt to bind now.
                                    if sub.is_none() {
                                        sub = bind_default_endpoint(
                                            en,
                                            &worker_tx,
                                            &mut coord,
                                            &worker_latest,
                                            hwnd_raw,
                                            notify_msg,
                                        );
                                    }
                                }
                            }
                            VolumeWatchCmd::RefreshDevices => {
                                if let Some(en) = enumerator.as_ref() {
                                    if sub.is_none() {
                                        sub = bind_default_endpoint(
                                            en,
                                            &worker_tx,
                                            &mut coord,
                                            &worker_latest,
                                            hwnd_raw,
                                            notify_msg,
                                        );
                                    } else {
                                        let devices = enumerate_output_devices_with(en);
                                        let ev = coord.on_device_list_refreshed(devices, None);
                                        publish_volume_event(
                                            &worker_latest,
                                            hwnd_raw,
                                            notify_msg,
                                            ev,
                                        );
                                    }
                                }
                            }
                            VolumeWatchCmd::SwitchDefaultDevice(device_id) => {
                                if set_default_audio_output(&device_id)
                                    && let Some(en) = enumerator.as_ref()
                                {
                                    let devices = enumerate_output_devices_with(en);
                                    let switched_name = devices
                                        .iter()
                                        .find(|d| d.id == device_id)
                                        .map(|d| d.name.clone());
                                    let ev = coord.on_device_list_refreshed(devices, switched_name);
                                    publish_volume_event(&worker_latest, hwnd_raw, notify_msg, ev);
                                }
                            }
                        }
                    }

                    if let Some(old) = sub.take() {
                        old.unregister();
                    }
                    if let (Some(en), Some(cb)) = (enumerator.take(), dev_cb.take()) {
                        unsafe {
                            let _ = en.UnregisterEndpointNotificationCallback(&cb);
                        }
                    }
                })
                .ok();

            Self { tx, latest, handle }
        }

        pub fn take_latest(&self) -> Option<VolumeWatchEvent> {
            self.latest.lock().ok().and_then(|mut g| g.take())
        }

        /// Requests an off-thread refresh of the active audio output device list.
        pub fn request_refresh_devices(&self) {
            let _ = self.tx.send(VolumeWatchCmd::RefreshDevices);
        }

        /// Requests an off-thread switch of the default Windows audio output endpoint.
        pub fn request_switch_default_device(&self, device_id: String) {
            let _ = self.tx.send(VolumeWatchCmd::SwitchDefaultDevice(device_id));
        }
    }

    impl Drop for VolumeWatcher {
        fn drop(&mut self) {
            let _ = self.tx.send(VolumeWatchCmd::Shutdown);
            if let Some(h) = self.handle.take() {
                let _ = h.join();
            }
        }
    }

    /// Reusable CoreAudio COM session for a thread that has already initialized COM.
    ///
    /// Lazily creates and caches `IMMDeviceEnumerator` across polls, clearing the cached
    /// interface on failure so subsequent polls recover cleanly.
    pub struct VolumeComSession {
        enumerator: Option<IMMDeviceEnumerator>,
    }

    impl Default for VolumeComSession {
        fn default() -> Self {
            Self::new()
        }
    }

    impl VolumeComSession {
        pub fn new() -> Self {
            Self { enumerator: None }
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
            let enumerator = self.ensure_enumerator()?;
            let Ok(device) = (unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) })
            else {
                self.enumerator = None;
                return None;
            };
            let endpoint: IAudioEndpointVolume =
                unsafe { device.Activate(CLSCTX_ALL, None) }.ok()?;
            let level = unsafe { endpoint.GetMasterVolumeLevelScalar() }.ok()?;
            let muted = unsafe { endpoint.GetMute() }.ok()?.as_bool();
            let device_name = device_friendly_name(&device);
            let is_headphone = is_headphone_device_name(&device_name);
            Some(VolumeSnapshot {
                level: level.clamp(0.0, 1.0),
                muted,
                device_name,
                is_headphone,
            })
        }

        /// Lists all active Windows audio output (render) devices using the cached
        /// `IMMDeviceEnumerator`.
        pub fn list_audio_output_devices(&mut self) -> Vec<AudioOutputDevice> {
            let Some(enumerator) = self.ensure_enumerator() else {
                return Vec::new();
            };
            enumerate_output_devices_with(enumerator)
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
        let enumerator: IMMDeviceEnumerator =
            unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_INPROC_SERVER) }.ok()?;
        let device = unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }.ok()?;
        let endpoint: IAudioEndpointVolume = unsafe { device.Activate(CLSCTX_ALL, None) }.ok()?;
        let cur = unsafe { endpoint.GetMasterVolumeLevelScalar() }.ok()?;
        let next = (cur + delta).clamp(0.0, 1.0);
        unsafe { endpoint.SetMasterVolumeLevelScalar(next, std::ptr::null()) }.ok()?;
        if next > 0.0 {
            let _ = unsafe { endpoint.SetMute(false, std::ptr::null()) };
        }
        sample_master_volume()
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
    fn volume_watch_coordinator_handles_callbacks_and_device_switch_reregistration() {
        let mut coord = VolumeWatchCoordinator::new();
        assert!(coord.should_rebind_for_default_change(true, Some("dev-1")));
        assert!(!coord.should_rebind_for_default_change(false, Some("dev-1")));

        // Initial endpoint bind does not mark device_switched.
        let init_ev = coord.on_endpoint_bound(
            "dev-1".into(),
            VolumeSnapshot {
                level: 0.50,
                muted: false,
                device_name: "Speakers (Realtek)".into(),
                is_headphone: false,
            },
            vec![AudioOutputDevice {
                id: "dev-1".into(),
                name: "Speakers (Realtek)".into(),
                is_default: true,
                is_headphone: false,
            }],
        );
        assert!(!init_ev.device_switched);
        assert_eq!(coord.active_device_id(), Some("dev-1"));

        // Duplicate default-device notification for the same endpoint does not rebind.
        assert!(!coord.should_rebind_for_default_change(true, Some("dev-1")));

        // IAudioEndpointVolumeCallback::OnNotify updates level/mute using cached metadata.
        assert!(coord.on_volume_notify(0.50, false).is_none());
        let vol_ev = coord.on_volume_notify(0.75, false).unwrap();
        assert!(!vol_ev.device_switched);
        assert_eq!(vol_ev.snapshot.percent(), 75);
        assert_eq!(vol_ev.snapshot.device_name, "Speakers (Realtek)");

        let mute_ev = coord.on_volume_notify(0.75, true).unwrap();
        assert!(mute_ev.snapshot.muted);
        assert_eq!(mute_ev.snapshot.percent(), 0);

        // Switching to headphones requires re-subscribing IAudioEndpointVolumeCallback.
        assert!(coord.should_rebind_for_default_change(true, Some("dev-2")));
        let switch_ev = coord.on_endpoint_bound(
            "dev-2".into(),
            VolumeSnapshot {
                level: 0.35,
                muted: false,
                device_name: "WH-1000XM5 Bluetooth Headset".into(),
                is_headphone: true,
            },
            vec![AudioOutputDevice {
                id: "dev-2".into(),
                name: "WH-1000XM5 Bluetooth Headset".into(),
                is_default: true,
                is_headphone: true,
            }],
        );
        assert!(switch_ev.device_switched);
        assert!(switch_ev.snapshot.is_headphone);
        assert!(switch_ev.devices.is_some());

        // Removing all default endpoints triggers rebind/clear cleanly.
        assert!(coord.should_rebind_for_default_change(true, None));
        coord.on_endpoint_cleared();
        assert_eq!(coord.active_device_id(), None);

        // Transient COM errors use bounded backoff and reset upon rebinding.
        assert_eq!(coord.record_error_backoff_ms(), 500);
        assert_eq!(coord.record_error_backoff_ms(), 1_500);
        assert_eq!(coord.record_error_backoff_ms(), 3_000);
        assert_eq!(coord.record_error_backoff_ms(), 5_000);
        assert_eq!(coord.record_error_backoff_ms(), 5_000);
    }
}
