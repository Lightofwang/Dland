//! Master audio volume monitor & active audio output device enumeration (WASAPI / Core Audio).

use std::sync::Mutex;
use std::time::{Duration, Instant};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

/// Initial retry backoff when no audio output endpoint is available or AudioSrv is restarting.
pub const VOLUME_INITIAL_RETRY_BACKOFF_MS: u64 = 2_000;
/// Maximum retry backoff cap when degraded.
pub const VOLUME_MAX_RETRY_BACKOFF_MS: u64 = 30_000;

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

/// Pure, deterministic exponential retry backoff state for degraded CoreAudio endpoint binding
/// (e.g. no active output device or AudioSrv restart).
#[derive(Debug, Clone)]
pub struct VolumeWatchBackoff {
    retry_at: Option<Instant>,
    retry_backoff_ms: u64,
}

impl Default for VolumeWatchBackoff {
    fn default() -> Self {
        Self::new()
    }
}

impl VolumeWatchBackoff {
    pub fn new() -> Self {
        Self {
            retry_at: None,
            retry_backoff_ms: VOLUME_INITIAL_RETRY_BACKOFF_MS,
        }
    }

    /// Marks the endpoint binding as healthy, clearing any pending retry deadline and resetting
    /// the backoff interval.
    pub fn mark_healthy(&mut self) {
        self.retry_at = None;
        self.retry_backoff_ms = VOLUME_INITIAL_RETRY_BACKOFF_MS;
    }

    /// Schedules the next retry using exponential backoff capped at [`VOLUME_MAX_RETRY_BACKOFF_MS`].
    pub fn mark_degraded(&mut self, now: Instant) {
        let delay_ms = self.retry_backoff_ms;
        self.retry_at = Some(now + Duration::from_millis(delay_ms));
        self.retry_backoff_ms = delay_ms.saturating_mul(2).min(VOLUME_MAX_RETRY_BACKOFF_MS);
    }

    pub fn is_degraded(&self) -> bool {
        self.retry_at.is_some()
    }

    /// Returns the remaining duration until the next retry, or `None` when healthy (watcher can
    /// sleep with `INFINITE` timeout).
    pub fn next_wait_timeout(&self, now: Instant) -> Option<Duration> {
        self.retry_at
            .map(|deadline| deadline.saturating_duration_since(now))
    }

    /// Returns `true` and clears the deadline once a scheduled retry has become due.
    pub fn take_due_retry(&mut self, now: Instant) -> bool {
        if self.retry_at.is_some_and(|t| now >= t) {
            self.retry_at = None;
            true
        } else {
            false
        }
    }
}

#[derive(Default)]
struct VolumeSlotState {
    latest: Option<VolumeSnapshot>,
    notified: bool,
}

/// Lock-guarded coalescing result slot delivering volume snapshots from `dland-volume-watcher`
/// (and CoreAudio callback threads) to the UI thread with at-most-one pending `PostMessageW`
/// notification.
pub struct VolumeSnapshotSlot {
    state: Mutex<VolumeSlotState>,
}

impl Default for VolumeSnapshotSlot {
    fn default() -> Self {
        Self::new()
    }
}

impl VolumeSnapshotSlot {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(VolumeSlotState::default()),
        }
    }

    /// Stores the latest snapshot and returns `true` when the caller should post a wake message
    /// to the UI thread.
    pub fn publish(&self, snap: VolumeSnapshot) -> bool {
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
    pub fn take(&self) -> Option<VolumeSnapshot> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        guard.notified = false;
        guard.latest.take()
    }

    /// Clears any queued snapshot (used when volume monitoring is disabled).
    pub fn clear(&self) {
        if let Ok(mut guard) = self.state.lock() {
            guard.latest = None;
            guard.notified = false;
        }
    }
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

    /// Resets cached volume snapshot and active HUD (used when volume monitoring is disabled).
    pub fn clear(&mut self) {
        self.last = None;
        self.active = None;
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
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Mutex};
    use std::thread::JoinHandle;
    use std::time::{Duration, Instant};

    use windows::Win32::Devices::FunctionDiscovery::PKEY_Device_FriendlyName;
    use windows::Win32::Foundation::{
        CloseHandle, HANDLE, PROPERTYKEY, WAIT_FAILED, WAIT_OBJECT_0, WAIT_TIMEOUT,
    };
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
    use windows::Win32::System::Threading::{
        CreateEventW, INFINITE, SetEvent, WaitForMultipleObjects,
    };
    use windows::core::{PCWSTR, Result as WinResult, implement};

    use super::{AudioOutputDevice, VolumeSnapshot, VolumeWatchBackoff, is_headphone_device_name};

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

    struct AutoResetEvent(HANDLE);

    // SAFETY: Win32 Event HANDLEs are kernel objects safe to signal/wait across threads;
    // `Arc<AutoResetEvent>` guarantees `CloseHandle` runs only after all holders drop.
    unsafe impl Send for AutoResetEvent {}
    unsafe impl Sync for AutoResetEvent {}

    impl AutoResetEvent {
        fn new() -> Option<Self> {
            let handle = unsafe { CreateEventW(None, false, false, PCWSTR::null()) }.ok()?;
            if handle.is_invalid() {
                None
            } else {
                Some(Self(handle))
            }
        }

        fn signal(&self) {
            unsafe {
                let _ = SetEvent(self.0);
            }
        }

        fn raw(&self) -> HANDLE {
            self.0
        }
    }

    impl Drop for AutoResetEvent {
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

    #[derive(Default)]
    struct CachedEndpointInfo {
        device_id: String,
        device_name: String,
        is_headphone: bool,
    }

    type SnapshotCallback = Arc<dyn Fn(VolumeSnapshot) + Send + Sync>;

    /// CoreAudio `IAudioEndpointVolumeCallback` implementation invoked on AudioSrv RPC threads
    /// whenever the bound render endpoint's master volume scalar or mute state changes.
    ///
    /// Strictly avoids any CoreAudio COM re-entry inside `OnNotify`.
    #[implement(IAudioEndpointVolumeCallback)]
    struct EndpointVolumeCallback {
        cached_info: Arc<Mutex<CachedEndpointInfo>>,
        stop_event: Arc<StopEvent>,
        on_snapshot: SnapshotCallback,
    }

    impl IAudioEndpointVolumeCallback_Impl for EndpointVolumeCallback_Impl {
        fn OnNotify(&self, pnotify: *mut AUDIO_VOLUME_NOTIFICATION_DATA) -> WinResult<()> {
            if pnotify.is_null() || self.stop_event.is_signaled() {
                return Ok(());
            }
            let (level, muted) = unsafe {
                let data = &*pnotify;
                (data.fMasterVolume.clamp(0.0, 1.0), data.bMuted.as_bool())
            };
            let (device_name, is_headphone) = match self.cached_info.lock() {
                Ok(info) => (info.device_name.clone(), info.is_headphone),
                Err(_) => (String::new(), false),
            };
            (self.on_snapshot)(VolumeSnapshot {
                level,
                muted,
                device_name,
                is_headphone,
            });
            Ok(())
        }
    }

    /// CoreAudio `IMMNotificationClient` implementation dispatching endpoint rebind/refresh
    /// signals to the dedicated `dland-volume-watcher` control thread without re-entering COM.
    #[implement(IMMNotificationClient)]
    struct DeviceNotificationClient {
        cached_info: Arc<Mutex<CachedEndpointInfo>>,
        rebind_event: Arc<AutoResetEvent>,
        stop_event: Arc<StopEvent>,
    }

    impl DeviceNotificationClient {
        fn matches_bound_or_unbound(&self, pwstrdeviceid: &PCWSTR) -> bool {
            let Ok(info) = self.cached_info.lock() else {
                return true;
            };
            if info.device_id.is_empty() {
                return true;
            }
            if pwstrdeviceid.is_null() {
                return false;
            }
            let incoming = unsafe { pwstrdeviceid.to_string() }.unwrap_or_default();
            incoming == info.device_id
        }
    }

    impl IMMNotificationClient_Impl for DeviceNotificationClient_Impl {
        fn OnDeviceStateChanged(
            &self,
            pwstrdeviceid: &PCWSTR,
            dwnewstate: DEVICE_STATE,
        ) -> WinResult<()> {
            if self.stop_event.is_signaled() {
                return Ok(());
            }
            let should_rebind = match self.cached_info.lock() {
                Ok(info) => {
                    if info.device_id.is_empty() {
                        dwnewstate == DEVICE_STATE_ACTIVE
                    } else if !pwstrdeviceid.is_null() {
                        let incoming = unsafe { pwstrdeviceid.to_string() }.unwrap_or_default();
                        incoming == info.device_id && dwnewstate != DEVICE_STATE_ACTIVE
                    } else {
                        false
                    }
                }
                Err(_) => true,
            };
            if should_rebind {
                self.rebind_event.signal();
            }
            Ok(())
        }

        fn OnDeviceAdded(&self, _pwstrdeviceid: &PCWSTR) -> WinResult<()> {
            if !self.stop_event.is_signaled()
                && self
                    .cached_info
                    .lock()
                    .is_ok_and(|info| info.device_id.is_empty())
            {
                self.rebind_event.signal();
            }
            Ok(())
        }

        fn OnDeviceRemoved(&self, _pwstrdeviceid: &PCWSTR) -> WinResult<()> {
            Ok(())
        }

        fn OnDefaultDeviceChanged(
            &self,
            flow: EDataFlow,
            role: ERole,
            _pwstrdefaultdeviceid: &PCWSTR,
        ) -> WinResult<()> {
            if !self.stop_event.is_signaled() && flow == eRender && role == eConsole {
                self.rebind_event.signal();
            }
            Ok(())
        }

        fn OnPropertyValueChanged(
            &self,
            pwstrdeviceid: &PCWSTR,
            key: &PROPERTYKEY,
        ) -> WinResult<()> {
            if !self.stop_event.is_signaled()
                && key.fmtid == PKEY_Device_FriendlyName.fmtid
                && key.pid == PKEY_Device_FriendlyName.pid
                && self.matches_bound_or_unbound(pwstrdeviceid)
            {
                self.rebind_event.signal();
            }
            Ok(())
        }
    }

    /// Dedicated event-driven CoreAudio volume & default-output watcher running on
    /// `"dland-volume-watcher"`.
    ///
    /// Uses `IAudioEndpointVolumeCallback` + `IMMNotificationClient` on an MTA COM control thread
    /// to push volume/mute/device changes with sub-16ms latency and zero idle CoreAudio polling.
    pub struct VolumeWatcher {
        stop_event: Arc<StopEvent>,
        join_handle: Option<JoinHandle<()>>,
    }

    impl VolumeWatcher {
        /// Spawns `"dland-volume-watcher"` and invokes `on_snapshot` whenever the default render
        /// endpoint's volume, mute state, or friendly name changes (including initial bind).
        pub fn spawn<F>(on_snapshot: F) -> Option<Self>
        where
            F: Fn(VolumeSnapshot) + Send + Sync + 'static,
        {
            let stop_event = Arc::new(StopEvent::new_manual_reset()?);
            let rebind_event = Arc::new(AutoResetEvent::new()?);
            let thread_stop = Arc::clone(&stop_event);
            let callback: SnapshotCallback = Arc::new(on_snapshot);

            let join_handle = std::thread::Builder::new()
                .name("dland-volume-watcher".into())
                .spawn(move || {
                    run_volume_watcher_loop(thread_stop, rebind_event, callback);
                })
                .ok()?;

            Some(Self {
                stop_event,
                join_handle: Some(join_handle),
            })
        }

        /// Signals the watcher thread to unregister CoreAudio callbacks, release COM resources,
        /// and exit cleanly (idempotent).
        pub fn shutdown(&mut self) {
            self.stop_event.signal();
            if let Some(handle) = self.join_handle.take() {
                let _ = handle.join();
            }
        }
    }

    impl Drop for VolumeWatcher {
        fn drop(&mut self) {
            self.shutdown();
        }
    }

    fn unbind_endpoint(
        bound_endpoint: &mut Option<IAudioEndpointVolume>,
        vol_callback: &IAudioEndpointVolumeCallback,
        cached_info: &Arc<Mutex<CachedEndpointInfo>>,
    ) {
        if let Some(ep) = bound_endpoint.take() {
            unsafe {
                let _ = ep.UnregisterControlChangeNotify(vol_callback);
            }
        }
        if let Ok(mut info) = cached_info.lock() {
            info.device_id.clear();
            info.device_name.clear();
            info.is_headphone = false;
        }
    }

    fn bind_default_endpoint(
        enumerator: &IMMDeviceEnumerator,
        bound_endpoint: &mut Option<IAudioEndpointVolume>,
        vol_callback: &IAudioEndpointVolumeCallback,
        cached_info: &Arc<Mutex<CachedEndpointInfo>>,
        stop_event: &StopEvent,
        on_snapshot: &SnapshotCallback,
    ) -> bool {
        unbind_endpoint(bound_endpoint, vol_callback, cached_info);

        let Ok(device) = (unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }) else {
            return false;
        };
        let Ok(endpoint): Result<IAudioEndpointVolume, _> =
            (unsafe { device.Activate(CLSCTX_ALL, None) })
        else {
            return false;
        };

        let device_id = device_id_string(&device);
        let device_name = device_friendly_name(&device);
        let is_headphone = is_headphone_device_name(&device_name);

        if let Ok(mut info) = cached_info.lock() {
            info.device_id = device_id;
            info.device_name = device_name.clone();
            info.is_headphone = is_headphone;
        }

        if unsafe { endpoint.RegisterControlChangeNotify(vol_callback) }.is_err() {
            if let Ok(mut info) = cached_info.lock() {
                info.device_id.clear();
                info.device_name.clear();
                info.is_headphone = false;
            }
            return false;
        }

        let initial_snap = match (unsafe { endpoint.GetMasterVolumeLevelScalar() }, unsafe {
            endpoint.GetMute()
        }) {
            (Ok(level), Ok(muted)) => Some(VolumeSnapshot {
                level: level.clamp(0.0, 1.0),
                muted: muted.as_bool(),
                device_name,
                is_headphone,
            }),
            _ => None,
        };

        *bound_endpoint = Some(endpoint);

        if let Some(snap) = initial_snap
            && !stop_event.is_signaled()
        {
            on_snapshot(snap);
        }
        true
    }

    fn recreate_enumerator(
        enumerator: &mut Option<IMMDeviceEnumerator>,
        notif_client: &IMMNotificationClient,
    ) -> bool {
        if let Some(old_enum) = enumerator.take() {
            unsafe {
                let _ = old_enum.UnregisterEndpointNotificationCallback(notif_client);
            }
        }
        let Ok(new_enum): Result<IMMDeviceEnumerator, _> =
            (unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_INPROC_SERVER) })
        else {
            return false;
        };
        if unsafe { new_enum.RegisterEndpointNotificationCallback(notif_client) }.is_err() {
            return false;
        }
        *enumerator = Some(new_enum);
        true
    }

    fn run_volume_watcher_loop(
        stop_event: Arc<StopEvent>,
        rebind_event: Arc<AutoResetEvent>,
        on_snapshot: SnapshotCallback,
    ) {
        // Initialize MTA COM first so `_com_guard` drops LAST after all COM interfaces are
        // explicitly unregistered and released.
        let _com_guard = ComMta::enter();

        let cached_info = Arc::new(Mutex::new(CachedEndpointInfo::default()));
        let vol_callback: IAudioEndpointVolumeCallback = EndpointVolumeCallback {
            cached_info: Arc::clone(&cached_info),
            stop_event: Arc::clone(&stop_event),
            on_snapshot: Arc::clone(&on_snapshot),
        }
        .into();
        let notif_client: IMMNotificationClient = DeviceNotificationClient {
            cached_info: Arc::clone(&cached_info),
            rebind_event: Arc::clone(&rebind_event),
            stop_event: Arc::clone(&stop_event),
        }
        .into();

        let mut enumerator: Option<IMMDeviceEnumerator> = None;
        let mut bound_endpoint: Option<IAudioEndpointVolume> = None;
        let mut backoff = VolumeWatchBackoff::new();

        // Initial registration and endpoint bind.
        if recreate_enumerator(&mut enumerator, &notif_client)
            && enumerator.as_ref().is_some_and(|e| {
                bind_default_endpoint(
                    e,
                    &mut bound_endpoint,
                    &vol_callback,
                    &cached_info,
                    &stop_event,
                    &on_snapshot,
                )
            })
        {
            backoff.mark_healthy();
        } else {
            backoff.mark_degraded(Instant::now());
        }

        let wait_handles = [stop_event.raw(), rebind_event.raw()];

        while !stop_event.is_signaled() {
            let timeout_ms = match backoff.next_wait_timeout(Instant::now()) {
                None => INFINITE,
                Some(dur) => dur.as_millis().min(u128::from(u32::MAX - 1)) as u32,
            };

            let wait_res = unsafe { WaitForMultipleObjects(&wait_handles, false, timeout_ms) };

            if wait_res == WAIT_OBJECT_0 || stop_event.is_signaled() {
                break;
            }

            let rebind_signaled = wait_res.0 == WAIT_OBJECT_0.0 + 1;
            let retry_due = backoff.take_due_retry(Instant::now());

            if wait_res == WAIT_FAILED {
                std::thread::sleep(Duration::from_millis(50));
                continue;
            }

            if !rebind_signaled && !retry_due && wait_res != WAIT_TIMEOUT {
                continue;
            }

            // On backoff retry (e.g. AudioSrv restart or previously failed enumerator creation),
            // recreate the enumerator cleanly; on live `IMMNotificationClient` signal, reuse the
            // active enumerator unless it is missing.
            let enumerator_ready = if retry_due || enumerator.is_none() {
                unbind_endpoint(&mut bound_endpoint, &vol_callback, &cached_info);
                recreate_enumerator(&mut enumerator, &notif_client)
            } else {
                true
            };

            if enumerator_ready
                && enumerator.as_ref().is_some_and(|e| {
                    bind_default_endpoint(
                        e,
                        &mut bound_endpoint,
                        &vol_callback,
                        &cached_info,
                        &stop_event,
                        &on_snapshot,
                    )
                })
            {
                backoff.mark_healthy();
            } else {
                backoff.mark_degraded(Instant::now());
            }
        }

        // Strict reverse-order teardown before `CoUninitialize`.
        unbind_endpoint(&mut bound_endpoint, &vol_callback, &cached_info);
        if let Some(enum_iface) = enumerator.take() {
            unsafe {
                let _ = enum_iface.UnregisterEndpointNotificationCallback(&notif_client);
            }
            drop(enum_iface);
        }
        drop(vol_callback);
        drop(notif_client);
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

        // Clearing resets cached snapshot and active HUD so next sample seeds cleanly
        prov.clear();
        assert!(prov.snapshot().is_none());
        assert!(prov.peek().is_none());
        assert!(
            prov.update_sample(
                VolumeSnapshot {
                    level: 0.75,
                    muted: false,
                    device_name: "Speakers (Realtek)".into(),
                    is_headphone: false,
                },
                UiLanguage::En,
            )
            .is_none()
        );
        assert!(prov.snapshot().is_some());
    }

    #[test]
    fn volume_snapshot_slot_coalesces_notifications_and_clears() {
        let slot = VolumeSnapshotSlot::default();
        assert!(slot.take().is_none());

        let s1 = VolumeSnapshot {
            level: 0.30,
            muted: false,
            device_name: "Speakers".into(),
            is_headphone: false,
        };
        let s2 = VolumeSnapshot {
            level: 0.55,
            muted: true,
            device_name: "Headphones".into(),
            is_headphone: true,
        };

        // First publish requests a UI wake; second publish overwrites and coalesces notification.
        assert!(slot.publish(s1));
        assert!(!slot.publish(s2.clone()));

        let taken = slot.take().expect("latest coalesced snapshot");
        assert_eq!(taken, s2);
        assert!(slot.take().is_none());

        // Subsequent publish after take requests a fresh wake, and clear resets everything.
        assert!(slot.publish(s2));
        slot.clear();
        assert!(slot.take().is_none());
        assert!(slot.publish(VolumeSnapshot::default()));
    }

    #[test]
    fn volume_watch_backoff_doubles_caps_and_resets_when_healthy() {
        let mut backoff = VolumeWatchBackoff::default();
        let t0 = Instant::now();
        assert!(!backoff.is_degraded());
        assert!(backoff.next_wait_timeout(t0).is_none());
        assert!(!backoff.take_due_retry(t0));

        // First degraded mark schedules 2s delay.
        backoff.mark_degraded(t0);
        assert!(backoff.is_degraded());
        assert_eq!(
            backoff.next_wait_timeout(t0),
            Some(Duration::from_millis(VOLUME_INITIAL_RETRY_BACKOFF_MS))
        );
        assert!(!backoff.take_due_retry(t0 + Duration::from_millis(1_999)));
        assert!(backoff.take_due_retry(t0 + Duration::from_millis(2_000)));
        assert!(!backoff.is_degraded());

        // Repeated failures double up to VOLUME_MAX_RETRY_BACKOFF_MS.
        let mut now = t0 + Duration::from_millis(2_000);
        for expected_ms in [4_000u64, 8_000, 16_000, 30_000, 30_000] {
            backoff.mark_degraded(now);
            assert_eq!(
                backoff.next_wait_timeout(now),
                Some(Duration::from_millis(expected_ms))
            );
            now += Duration::from_millis(expected_ms);
            assert!(backoff.take_due_retry(now));
        }

        // Healthy mark resets backoff back to initial interval.
        backoff.mark_degraded(now);
        backoff.mark_healthy();
        assert!(!backoff.is_degraded());
        assert!(backoff.next_wait_timeout(now).is_none());
        backoff.mark_degraded(now);
        assert_eq!(
            backoff.next_wait_timeout(now),
            Some(Duration::from_millis(VOLUME_INITIAL_RETRY_BACKOFF_MS))
        );
    }
}
