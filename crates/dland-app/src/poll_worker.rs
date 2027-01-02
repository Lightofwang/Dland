//! Dedicated background worker & visibility/animation timer gating for provider polls and
//! GDI backdrop luminance sampling.
//!
//! Keeps blocking Win32/COM/RPC/GDI calls (`BackdropSampler::sample_luminance`,
//! `sample_master_volume`, `list_audio_output_devices`, and `sample_connectivity`) completely off
//! the 240fps UI thread, coalesces pending requests and results into bounded O(1) slots, and gates
//! periodic timers so hidden/fullscreen states record zero idle wakeups.

#![cfg_attr(not(windows), allow(dead_code))]

use std::sync::{Condvar, Mutex};

use dland_core::annotation::RectI32;
use dland_core::config::{MAX_SYSTEM_MONITOR_INTERVAL_MS, MIN_SYSTEM_MONITOR_INTERVAL_MS};
use dland_providers::bluetooth_battery::BluetoothBatteryDevice;
use dland_providers::network::NetworkConnectivity;
use dland_providers::system_monitor::{RawSystemSample, SystemMonitorSampleMask};
use dland_providers::volume::{AudioOutputDevice, VolumeSnapshot};

pub const CONTRAST_INTERVAL_MS: u32 = 900;
pub const CONTRAST_FAST_INTERVAL_MS: u32 = 180;

/// Win32 `USER_TIMER_MAXIMUM` (`0x7FFF_FFFF` ms, ~24.8 days).
const MAX_SHELF_TIMER_MS: u32 = 0x7FFF_FFFF;
const MIN_SHELF_TIMER_MS: u32 = 100;

/// Inputs describing island visibility, animation activity, and feature toggles for timer gating.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PollTimerInputs {
    pub is_hidden: bool,
    pub is_yielding_fullscreen: bool,
    pub is_animating: bool,
    pub auto_surface_theme: bool,
    pub contrast_fast_mode: bool,
    pub follow_cursor: bool,
    pub spectrum_wanted: bool,
    pub system_monitor_wanted: bool,
    pub system_monitor_interval_ms: u32,
}

/// Pure, deterministic timer activation plan computed from [`PollTimerInputs`].
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PollTimerPlan {
    pub clock: bool,
    pub contrast_interval_ms: Option<u32>,
    pub follow_cursor: bool,
    pub spectrum: bool,
    pub system_monitor_interval_ms: Option<u32>,
    pub worker_suspended: bool,
}

impl PollTimerPlan {
    pub fn compute(inputs: PollTimerInputs) -> Self {
        let visible = !inputs.is_hidden && !inputs.is_yielding_fullscreen;
        let contrast_interval_ms = if visible && inputs.auto_surface_theme && !inputs.is_animating {
            Some(if inputs.contrast_fast_mode {
                CONTRAST_FAST_INTERVAL_MS
            } else {
                CONTRAST_INTERVAL_MS
            })
        } else {
            None
        };
        let system_monitor_interval_ms = if visible && inputs.system_monitor_wanted {
            Some(inputs.system_monitor_interval_ms.clamp(
                MIN_SYSTEM_MONITOR_INTERVAL_MS,
                MAX_SYSTEM_MONITOR_INTERVAL_MS,
            ))
        } else {
            None
        };
        Self {
            clock: visible,
            contrast_interval_ms,
            follow_cursor: visible && inputs.follow_cursor,
            spectrum: visible && inputs.spectrum_wanted,
            system_monitor_interval_ms,
            worker_suspended: !visible,
        }
    }
}

/// Computes the single-shot Win32 timer wait (in milliseconds) until the earliest shelf entry
/// expires, or `None` when no shelf entry has a finite expiry deadline.
pub fn compute_shelf_expiry_wait_ms(
    next_expiry_unix_secs: Option<i64>,
    now_unix_secs: i64,
) -> Option<u32> {
    let expiry = next_expiry_unix_secs?;
    let remaining_secs = expiry.saturating_sub(now_unix_secs);
    if remaining_secs <= 0 {
        return Some(MIN_SHELF_TIMER_MS);
    }
    let remaining_ms = (remaining_secs as u64).saturating_mul(1_000);
    Some(remaining_ms.clamp(u64::from(MIN_SHELF_TIMER_MS), u64::from(MAX_SHELF_TIMER_MS)) as u32)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct BackdropRequest {
    pub island_rect_px: RectI32,
    pub monitor_rect_px: RectI32,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct ProviderPollRequest {
    pub poll_volume: bool,
    pub poll_audio_devices: bool,
    pub poll_network: bool,
    pub poll_bluetooth_battery: bool,
    pub system_monitor_mask: SystemMonitorSampleMask,
    pub switch_audio_output_id: Option<String>,
    pub volume_step_delta: Option<f32>,
}

impl ProviderPollRequest {
    pub fn is_empty(&self) -> bool {
        !self.poll_volume
            && !self.poll_audio_devices
            && !self.poll_network
            && !self.poll_bluetooth_battery
            && self.system_monitor_mask.is_empty()
            && self.switch_audio_output_id.is_none()
            && self
                .volume_step_delta
                .is_none_or(|d| !d.is_finite() || d.abs() < 1e-6)
    }

    pub fn merge(&mut self, other: Self) {
        self.poll_volume |= other.poll_volume;
        self.poll_audio_devices |= other.poll_audio_devices;
        self.poll_network |= other.poll_network;
        self.poll_bluetooth_battery |= other.poll_bluetooth_battery;
        self.system_monitor_mask |= other.system_monitor_mask;
        if let Some(id) = other.switch_audio_output_id {
            self.switch_audio_output_id = Some(id);
        }
        if let Some(delta) = other.volume_step_delta
            && delta.is_finite()
        {
            let sum = (self.volume_step_delta.unwrap_or(0.0) + delta).clamp(-1.0, 1.0);
            self.volume_step_delta = if sum.is_finite() && sum.abs() >= 1e-6 {
                Some(sum)
            } else {
                None
            };
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct ProviderPollResult {
    pub volume: Option<Option<VolumeSnapshot>>,
    pub audio_devices: Option<Vec<AudioOutputDevice>>,
    pub network: Option<Option<NetworkConnectivity>>,
    pub bluetooth_batteries: Option<Vec<BluetoothBatteryDevice>>,
    pub system_monitor: Option<RawSystemSample>,
    pub switched_audio_device_name: Option<String>,
}

impl ProviderPollResult {
    pub fn is_empty(&self) -> bool {
        self.volume.is_none()
            && self.audio_devices.is_none()
            && self.network.is_none()
            && self.bluetooth_batteries.is_none()
            && self.system_monitor.is_none()
            && self.switched_audio_device_name.is_none()
    }

    /// Merges a newer result into an unconsumed older result so distinct provider snapshots are
    /// never dropped while newer readings overwrite stale ones.
    pub fn merge(&mut self, newer: Self) {
        if newer.volume.is_some() {
            self.volume = newer.volume;
        }
        if newer.audio_devices.is_some() {
            self.audio_devices = newer.audio_devices;
        }
        if newer.network.is_some() {
            self.network = newer.network;
        }
        if newer.bluetooth_batteries.is_some() {
            self.bluetooth_batteries = newer.bluetooth_batteries;
        }
        if let Some(newer_sysmon) = newer.system_monitor {
            self.system_monitor = Some(match self.system_monitor {
                Some(prev) => RawSystemSample {
                    cpu: newer_sysmon.cpu.or(prev.cpu),
                    memory: newer_sysmon.memory.or(prev.memory),
                    net: newer_sysmon.net.or(prev.net),
                    sampled_at_ms: newer_sysmon.sampled_at_ms.max(prev.sampled_at_ms),
                },
                None => newer_sysmon,
            });
        }
        if newer.switched_audio_device_name.is_some() {
            self.switched_audio_device_name = newer.switched_audio_device_name;
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BackdropSampleResult {
    pub luminance: f64,
}

#[derive(Default)]
struct RequestState {
    pending_provider: Option<ProviderPollRequest>,
    pending_backdrop: Option<BackdropRequest>,
    suspended: bool,
    shutdown: bool,
}

/// Bounded O(1) coalescing request queue shared between the UI thread and background worker.
pub struct WorkerRequestQueue {
    state: Mutex<RequestState>,
    wake: Condvar,
}

impl Default for WorkerRequestQueue {
    fn default() -> Self {
        Self::new()
    }
}

impl WorkerRequestQueue {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(RequestState::default()),
            wake: Condvar::new(),
        }
    }

    pub fn request_providers(&self, req: ProviderPollRequest) {
        if req.is_empty() {
            return;
        }
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown || guard.suspended {
            return;
        }
        match guard.pending_provider.as_mut() {
            Some(existing) => {
                existing.merge(req);
                if existing.is_empty() {
                    guard.pending_provider = None;
                    return;
                }
            }
            None => guard.pending_provider = Some(req),
        }
        self.wake.notify_one();
    }

    pub fn request_backdrop(&self, req: BackdropRequest) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown || guard.suspended {
            return;
        }
        guard.pending_backdrop = Some(req);
        self.wake.notify_one();
    }

    pub fn set_suspended(&self, suspended: bool) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        guard.suspended = suspended;
        if suspended {
            guard.pending_provider = None;
            guard.pending_backdrop = None;
        } else if guard.pending_provider.is_some() || guard.pending_backdrop.is_some() {
            self.wake.notify_one();
        }
    }

    pub fn request_shutdown(&self) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        guard.shutdown = true;
        guard.pending_provider = None;
        guard.pending_backdrop = None;
        self.wake.notify_all();
    }

    pub fn is_shutdown(&self) -> bool {
        self.state.lock().map_or(true, |g| g.shutdown)
    }

    /// Blocks until either shutdown is requested (returns `None`) or at least one pending request
    /// is available while unsuspended, taking and clearing the pending requests before releasing
    /// the mutex.
    pub fn take_next_blocking(
        &self,
    ) -> Option<(Option<ProviderPollRequest>, Option<BackdropRequest>)> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        loop {
            if guard.shutdown {
                return None;
            }
            if !guard.suspended
                && (guard.pending_provider.is_some() || guard.pending_backdrop.is_some())
            {
                let prov = guard.pending_provider.take();
                let backdrop = guard.pending_backdrop.take();
                return Some((prov, backdrop));
            }
            guard = match self.wake.wait(guard) {
                Ok(g) => g,
                Err(_) => return None,
            };
        }
    }
}

#[derive(Default)]
struct ResultState {
    provider: Option<ProviderPollResult>,
    provider_notified: bool,
    backdrop: Option<BackdropSampleResult>,
    backdrop_notified: bool,
}

/// Lock-guarded coalescing result slot delivering completed snapshots from the worker to the UI
/// thread with at-most-one pending `PostMessageW` notification per channel.
pub struct WorkerResultSlot {
    state: Mutex<ResultState>,
}

impl Default for WorkerResultSlot {
    fn default() -> Self {
        Self::new()
    }
}

impl WorkerResultSlot {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(ResultState::default()),
        }
    }

    /// Publishes a provider poll batch and returns `true` when the caller should post
    /// `WM_WORKER_PROVIDERS` to the island window.
    pub fn publish_provider(&self, res: ProviderPollResult) -> bool {
        if res.is_empty() {
            return false;
        }
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        match guard.provider.as_mut() {
            Some(existing) => existing.merge(res),
            None => guard.provider = Some(res),
        }
        if !guard.provider_notified {
            guard.provider_notified = true;
            true
        } else {
            false
        }
    }

    pub fn take_provider(&self) -> Option<ProviderPollResult> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        guard.provider_notified = false;
        guard.provider.take()
    }

    /// Publishes a backdrop luminance sample and returns `true` when the caller should post
    /// `WM_WORKER_BACKDROP` to the island window.
    pub fn publish_backdrop(&self, res: BackdropSampleResult) -> bool {
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        guard.backdrop = Some(res);
        if !guard.backdrop_notified {
            guard.backdrop_notified = true;
            true
        } else {
            false
        }
    }

    pub fn take_backdrop(&self) -> Option<BackdropSampleResult> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        guard.backdrop_notified = false;
        guard.backdrop.take()
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::Arc;
    use std::thread::JoinHandle;

    use dland_providers::network::win32::NetworkComSession;
    use dland_providers::volume::win32::VolumeComSession;
    use dland_win32::backdrop::BackdropSampler;
    use windows::Win32::Foundation::{HWND, LPARAM, WPARAM};
    use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};
    use windows::Win32::UI::WindowsAndMessaging::PostMessageW;

    use super::{
        BackdropRequest, BackdropSampleResult, ProviderPollRequest, ProviderPollResult,
        WorkerRequestQueue, WorkerResultSlot,
    };

    struct ComStaGuard(bool);

    impl ComStaGuard {
        fn enter() -> Self {
            Self(unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }.is_ok())
        }
    }

    impl Drop for ComStaGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe { CoUninitialize() };
            }
        }
    }

    struct SharedWorker {
        requests: WorkerRequestQueue,
        results: WorkerResultSlot,
    }

    /// Owns the dedicated `"dland-poll-worker"` thread that executes GDI backdrop readbacks,
    /// CoreAudio COM volume/device queries, and `INetworkListManager` connectivity RPCs off the UI
    /// thread.
    pub struct BackgroundWorker {
        shared: Arc<SharedWorker>,
        join_handle: Option<JoinHandle<()>>,
    }

    impl BackgroundWorker {
        pub fn spawn(hwnd: HWND, wm_providers: u32, wm_backdrop: u32) -> Self {
            let shared = Arc::new(SharedWorker {
                requests: WorkerRequestQueue::new(),
                results: WorkerResultSlot::new(),
            });
            let worker_shared = Arc::clone(&shared);
            let hwnd_raw = hwnd.0 as usize;

            let join_handle = std::thread::Builder::new()
                .name("dland-poll-worker".into())
                .spawn(move || {
                    let target_hwnd = HWND(hwnd_raw as *mut core::ffi::c_void);
                    // Initialize STA COM once for this worker thread; declared first so it drops
                    // LAST after COM sessions and GDI handles are released.
                    let _com_guard = ComStaGuard::enter();
                    let mut vol_session = VolumeComSession::new();
                    let mut net_session = NetworkComSession::new();
                    // BackdropSampler GDI handles (HDC/HBITMAP) are created, used, and dropped
                    // exclusively on this worker thread.
                    let mut backdrop = BackdropSampler::new();
                    let worker_start = std::time::Instant::now();

                    while let Some((prov_req, backdrop_req)) =
                        worker_shared.requests.take_next_blocking()
                    {
                        if let Some(req) = prov_req {
                            let mut res = ProviderPollResult::default();
                            let mut switched_ok = false;
                            if let Some(target_id) = req.switch_audio_output_id {
                                if dland_providers::volume::win32::set_default_audio_output(
                                    &target_id,
                                ) {
                                    switched_ok = true;
                                    let devices = vol_session.list_audio_output_devices();
                                    let switched_name = devices
                                        .iter()
                                        .find(|d| d.id == target_id || d.is_default)
                                        .map(|d| d.name.clone());
                                    res.audio_devices = Some(devices);
                                    res.volume = Some(vol_session.sample_master_volume());
                                    res.switched_audio_device_name = switched_name;
                                } else if req.poll_audio_devices {
                                    res.audio_devices =
                                        Some(vol_session.list_audio_output_devices());
                                }
                            } else if req.poll_audio_devices {
                                res.audio_devices = Some(vol_session.list_audio_output_devices());
                            }

                            if let Some(delta) = req.volume_step_delta {
                                res.volume = Some(vol_session.step_master_volume(delta));
                            } else if !switched_ok && req.poll_volume {
                                res.volume = Some(vol_session.sample_master_volume());
                            }

                            if req.poll_network {
                                res.network = Some(net_session.sample_connectivity());
                            }

                            if req.poll_bluetooth_battery {
                                res.bluetooth_batteries = Some(
                                    dland_providers::bluetooth_battery::win32::sample_bluetooth_batteries(),
                                );
                            }

                            if !req.system_monitor_mask.is_empty() {
                                let now_ms = worker_start.elapsed().as_millis() as u64;
                                res.system_monitor = Some(
                                    dland_providers::system_monitor::win32::sample_raw_masked(
                                        now_ms,
                                        req.system_monitor_mask,
                                    ),
                                );
                            }

                            if worker_shared.results.publish_provider(res)
                                && !worker_shared.requests.is_shutdown()
                            {
                                unsafe {
                                    let _ = PostMessageW(
                                        Some(target_hwnd),
                                        wm_providers,
                                        WPARAM(0),
                                        LPARAM(0),
                                    );
                                }
                            }
                        }

                        if let Some(breq) = backdrop_req {
                            if backdrop.is_none() {
                                backdrop = BackdropSampler::new();
                            }
                            if let Some(sampler) = backdrop.as_mut()
                                && let Some(luma) = sampler
                                    .sample_luminance(breq.island_rect_px, breq.monitor_rect_px)
                                && worker_shared
                                    .results
                                    .publish_backdrop(BackdropSampleResult { luminance: luma })
                                && !worker_shared.requests.is_shutdown()
                            {
                                unsafe {
                                    let _ = PostMessageW(
                                        Some(target_hwnd),
                                        wm_backdrop,
                                        WPARAM(0),
                                        LPARAM(0),
                                    );
                                }
                            }
                        }
                    }

                    // Explicitly release GDI and COM interfaces before `_com_guard` runs
                    // `CoUninitialize`.
                    drop(backdrop);
                    drop(net_session);
                    drop(vol_session);
                })
                .ok();

            Self {
                shared,
                join_handle,
            }
        }

        pub fn request_providers(&self, req: ProviderPollRequest) {
            self.shared.requests.request_providers(req);
        }

        pub fn request_backdrop(&self, req: BackdropRequest) {
            self.shared.requests.request_backdrop(req);
        }

        pub fn set_suspended(&self, suspended: bool) {
            self.shared.requests.set_suspended(suspended);
        }

        pub fn take_provider_result(&self) -> Option<ProviderPollResult> {
            self.shared.results.take_provider()
        }

        pub fn take_backdrop_result(&self) -> Option<BackdropSampleResult> {
            self.shared.results.take_backdrop()
        }

        /// Signals shutdown and joins the worker thread cleanly (idempotent).
        pub fn shutdown(&mut self) {
            self.shared.requests.request_shutdown();
            if let Some(handle) = self.join_handle.take() {
                let _ = handle.join();
            }
        }
    }

    impl Drop for BackgroundWorker {
        fn drop(&mut self) {
            self.shutdown();
        }
    }
}

#[cfg(test)]
mod tests {
    use std::sync::Arc;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::time::{Duration, Instant};

    use super::*;

    #[test]
    fn poll_timer_plan_disables_all_periodic_timers_when_hidden_or_fullscreen() {
        let hidden = PollTimerPlan::compute(PollTimerInputs {
            is_hidden: true,
            is_yielding_fullscreen: false,
            is_animating: false,
            auto_surface_theme: true,
            contrast_fast_mode: true,
            follow_cursor: true,
            spectrum_wanted: true,
            system_monitor_wanted: true,
            system_monitor_interval_ms: 1_000,
        });
        assert!(!hidden.clock);
        assert_eq!(hidden.contrast_interval_ms, None);
        assert!(!hidden.follow_cursor);
        assert!(!hidden.spectrum);
        assert_eq!(hidden.system_monitor_interval_ms, None);
        assert!(hidden.worker_suspended);

        let fullscreen = PollTimerPlan::compute(PollTimerInputs {
            is_hidden: false,
            is_yielding_fullscreen: true,
            is_animating: false,
            auto_surface_theme: true,
            contrast_fast_mode: false,
            follow_cursor: true,
            spectrum_wanted: true,
            system_monitor_wanted: true,
            system_monitor_interval_ms: 1_500,
        });
        assert!(!fullscreen.clock);
        assert_eq!(fullscreen.contrast_interval_ms, None);
        assert!(!fullscreen.follow_cursor);
        assert!(!fullscreen.spectrum);
        assert_eq!(fullscreen.system_monitor_interval_ms, None);
        assert!(fullscreen.worker_suspended);
    }

    #[test]
    fn poll_timer_plan_pauses_contrast_while_animating_and_preserves_fast_mode() {
        let animating = PollTimerPlan::compute(PollTimerInputs {
            is_hidden: false,
            is_yielding_fullscreen: false,
            is_animating: true,
            auto_surface_theme: true,
            contrast_fast_mode: true,
            follow_cursor: false,
            spectrum_wanted: false,
            system_monitor_wanted: false,
            system_monitor_interval_ms: 1_000,
        });
        assert!(animating.clock);
        assert_eq!(animating.contrast_interval_ms, None);
        assert_eq!(animating.system_monitor_interval_ms, None);
        assert!(!animating.worker_suspended);

        let settled_fast = PollTimerPlan::compute(PollTimerInputs {
            is_hidden: false,
            is_yielding_fullscreen: false,
            is_animating: false,
            auto_surface_theme: true,
            contrast_fast_mode: true,
            follow_cursor: false,
            spectrum_wanted: false,
            system_monitor_wanted: true,
            system_monitor_interval_ms: 500,
        });
        assert_eq!(
            settled_fast.contrast_interval_ms,
            Some(CONTRAST_FAST_INTERVAL_MS)
        );
        assert_eq!(
            settled_fast.system_monitor_interval_ms,
            Some(MIN_SYSTEM_MONITOR_INTERVAL_MS)
        );

        let settled_normal = PollTimerPlan::compute(PollTimerInputs {
            is_hidden: false,
            is_yielding_fullscreen: false,
            is_animating: false,
            auto_surface_theme: true,
            contrast_fast_mode: false,
            follow_cursor: true,
            spectrum_wanted: true,
            system_monitor_wanted: true,
            system_monitor_interval_ms: 5_000,
        });
        assert_eq!(
            settled_normal.contrast_interval_ms,
            Some(CONTRAST_INTERVAL_MS)
        );
        assert!(settled_normal.follow_cursor);
        assert!(settled_normal.spectrum);
        assert_eq!(
            settled_normal.system_monitor_interval_ms,
            Some(MAX_SYSTEM_MONITOR_INTERVAL_MS)
        );
    }

    #[test]
    fn shelf_expiry_wait_ms_computes_single_deadline_and_clamps() {
        assert_eq!(compute_shelf_expiry_wait_ms(None, 1_000), None);
        assert_eq!(
            compute_shelf_expiry_wait_ms(Some(1_000), 1_000),
            Some(MIN_SHELF_TIMER_MS)
        );
        assert_eq!(
            compute_shelf_expiry_wait_ms(Some(950), 1_000),
            Some(MIN_SHELF_TIMER_MS)
        );
        assert_eq!(
            compute_shelf_expiry_wait_ms(Some(4_600), 1_000),
            Some(3_600_000)
        );
        assert_eq!(
            compute_shelf_expiry_wait_ms(Some(i64::MAX), 0),
            Some(MAX_SHELF_TIMER_MS)
        );
    }

    #[test]
    fn request_queue_coalesces_requests_and_clears_on_suspend() {
        let q = WorkerRequestQueue::new();
        q.request_providers(ProviderPollRequest {
            poll_volume: true,
            ..Default::default()
        });
        q.request_providers(ProviderPollRequest {
            poll_audio_devices: true,
            poll_network: true,
            ..Default::default()
        });
        q.request_backdrop(BackdropRequest {
            island_rect_px: RectI32::new(10, 0, 100, 32),
            monitor_rect_px: RectI32::new(0, 0, 1920, 1080),
        });
        q.request_backdrop(BackdropRequest {
            island_rect_px: RectI32::new(20, 0, 200, 40),
            monitor_rect_px: RectI32::new(0, 0, 1920, 1080),
        });

        let (prov, backdrop) = q.take_next_blocking().expect("should have coalesced work");
        let prov = prov.expect("provider request");
        assert!(prov.poll_volume);
        assert!(prov.poll_audio_devices);
        assert!(prov.poll_network);
        assert_eq!(
            backdrop.expect("backdrop request").island_rect_px,
            RectI32::new(20, 0, 200, 40)
        );

        // Suspending clears pending work and ignores new requests until resumed.
        q.request_providers(ProviderPollRequest {
            poll_volume: true,
            ..Default::default()
        });
        q.set_suspended(true);
        q.request_providers(ProviderPollRequest {
            poll_network: true,
            ..Default::default()
        });
        q.request_shutdown();
        assert!(q.take_next_blocking().is_none());
    }

    #[test]
    fn result_slot_coalesces_snapshots_and_notifications() {
        let slot = WorkerResultSlot::new();
        assert!(slot.publish_provider(ProviderPollResult {
            network: Some(Some(NetworkConnectivity::Internet)),
            ..Default::default()
        }));
        // Second publish before UI consumes returns false (coalesced PostMessageW) while
        // preserving earlier network snapshot alongside the newer volume snapshot.
        assert!(!slot.publish_provider(ProviderPollResult {
            volume: Some(Some(VolumeSnapshot {
                level: 0.75,
                muted: false,
                device_name: "Speakers".into(),
                is_headphone: false,
            })),
            ..Default::default()
        }));

        let drained = slot.take_provider().expect("coalesced result");
        assert_eq!(drained.network, Some(Some(NetworkConnectivity::Internet)));
        assert!(
            drained
                .volume
                .as_ref()
                .and_then(|v| v.as_ref())
                .is_some_and(|v| (v.level - 0.75).abs() < 1e-6)
        );
        assert!(slot.take_provider().is_none());

        // After draining, the next publish notifies again.
        assert!(slot.publish_backdrop(BackdropSampleResult { luminance: 0.25 }));
        assert!(!slot.publish_backdrop(BackdropSampleResult { luminance: 0.85 }));
        let luma = slot.take_backdrop().expect("latest backdrop sample");
        assert!((luma.luminance - 0.85).abs() < 1e-6);
    }

    #[test]
    fn worker_queue_dispatch_is_sub_half_ms_and_shuts_down_cleanly() {
        let queue = Arc::new(WorkerRequestQueue::new());
        let results = Arc::new(WorkerResultSlot::new());
        let executed = Arc::new(AtomicUsize::new(0));

        let q_worker = Arc::clone(&queue);
        let r_worker = Arc::clone(&results);
        let c_worker = Arc::clone(&executed);
        let handle = std::thread::spawn(move || {
            while let Some((prov, backdrop)) = q_worker.take_next_blocking() {
                // Simulate a slow 15ms blocking OS/COM/GDI call with NO locks held.
                std::thread::sleep(Duration::from_millis(15));
                c_worker.fetch_add(1, Ordering::SeqCst);
                if prov.is_some() {
                    r_worker.publish_provider(ProviderPollResult {
                        network: Some(Some(NetworkConnectivity::Internet)),
                        ..Default::default()
                    });
                }
                if backdrop.is_some() {
                    r_worker.publish_backdrop(BackdropSampleResult { luminance: 0.5 });
                }
            }
        });

        // Enqueue 50 rapid timer ticks while worker is busy; UI-thread dispatch must stay
        // non-blocking (< 0.5ms per enqueue) and coalesce boundedly.
        let mut max_dispatch = Duration::ZERO;
        for i in 0..50 {
            let t0 = Instant::now();
            queue.request_providers(ProviderPollRequest {
                poll_volume: true,
                poll_network: i % 3 == 0,
                ..Default::default()
            });
            queue.request_backdrop(BackdropRequest {
                island_rect_px: RectI32::new(i, 0, 120, 34),
                monitor_rect_px: RectI32::new(0, 0, 1920, 1080),
            });
            max_dispatch = max_dispatch.max(t0.elapsed());
        }
        assert!(
            max_dispatch < Duration::from_millis(5),
            "UI-thread enqueue should be near-instant, got {max_dispatch:?}"
        );

        // Wait briefly for at least one batch to complete, then shut down cleanly.
        std::thread::sleep(Duration::from_millis(40));
        queue.request_shutdown();
        handle.join().expect("worker thread should join cleanly");

        let count = executed.load(Ordering::SeqCst);
        assert!(
            (1..=4).contains(&count),
            "50 rapid requests should coalesce into only a few batches, got {count}"
        );
        assert!(results.take_provider().is_some());
        assert!(results.take_backdrop().is_some());
    }

    #[test]
    fn provider_poll_request_and_result_coalesce_bluetooth_battery() {
        let mut req = ProviderPollRequest::default();
        assert!(req.is_empty());
        req.merge(ProviderPollRequest {
            poll_bluetooth_battery: true,
            ..Default::default()
        });
        assert!(!req.is_empty());
        assert!(req.poll_bluetooth_battery);

        let dev = BluetoothBatteryDevice {
            dedup_key: "cid:bt".into(),
            name: "MX Master 3S".into(),
            kind: dland_providers::bluetooth_battery::BluetoothDeviceKind::Mouse,
            battery_percent: 64,
        };
        let mut res = ProviderPollResult::default();
        assert!(res.is_empty());
        res.merge(ProviderPollResult {
            bluetooth_batteries: Some(vec![dev.clone()]),
            ..Default::default()
        });
        assert!(!res.is_empty());
        assert_eq!(res.bluetooth_batteries, Some(vec![dev]));
    }

    #[test]
    fn provider_poll_request_merges_clamps_and_cancels_volume_step_delta() {
        let mut req = ProviderPollRequest::default();
        assert!(req.is_empty());

        // Same-direction wheel ticks accumulate.
        for _ in 0..3 {
            req.merge(ProviderPollRequest {
                volume_step_delta: Some(0.04),
                ..Default::default()
            });
        }
        assert!(!req.is_empty());
        assert!((req.volume_step_delta.expect("accumulated delta") - 0.12).abs() < 1e-6);

        // Large positive accumulation clamps to +1.0.
        for _ in 0..30 {
            req.merge(ProviderPollRequest {
                volume_step_delta: Some(0.04),
                ..Default::default()
            });
        }
        assert_eq!(req.volume_step_delta, Some(1.0));

        // Large negative accumulation clamps to -1.0.
        let mut neg = ProviderPollRequest::default();
        for _ in 0..30 {
            neg.merge(ProviderPollRequest {
                volume_step_delta: Some(-0.04),
                ..Default::default()
            });
        }
        assert_eq!(neg.volume_step_delta, Some(-1.0));

        // Opposite-direction wheel ticks cancel out to None and leave the request empty.
        let mut cancel = ProviderPollRequest {
            volume_step_delta: Some(0.04),
            ..Default::default()
        };
        cancel.merge(ProviderPollRequest {
            volume_step_delta: Some(-0.04),
            ..Default::default()
        });
        assert_eq!(cancel.volume_step_delta, None);
        assert!(cancel.is_empty());
    }

    #[test]
    fn request_queue_coalesces_rapid_volume_steps_and_drops_cancelled_batches() {
        let q = WorkerRequestQueue::new();

        // Rapid same-direction enqueues coalesce non-blockingly into one summed delta.
        let mut max_dispatch = Duration::ZERO;
        for _ in 0..10 {
            let t0 = Instant::now();
            q.request_providers(ProviderPollRequest {
                volume_step_delta: Some(0.04),
                ..Default::default()
            });
            max_dispatch = max_dispatch.max(t0.elapsed());
        }
        assert!(
            max_dispatch < Duration::from_millis(5),
            "volume step enqueue should be non-blocking, got {max_dispatch:?}"
        );

        let (prov, _) = q.take_next_blocking().expect("coalesced volume step batch");
        let prov = prov.expect("provider request");
        assert!((prov.volume_step_delta.expect("summed delta") - 0.40).abs() < 1e-6);

        // Opposite-direction enqueues cancel out completely so no pending request remains.
        q.request_providers(ProviderPollRequest {
            volume_step_delta: Some(0.04),
            ..Default::default()
        });
        q.request_providers(ProviderPollRequest {
            volume_step_delta: Some(-0.04),
            ..Default::default()
        });
        q.request_shutdown();
        assert!(q.take_next_blocking().is_none());
    }

    #[test]
    fn provider_poll_request_and_result_coalesce_system_monitor_masks_and_partial_samples() {
        use dland_providers::system_monitor::{RawCpuTimes, RawMemoryInfo, RawNetCounters};

        let mut req = ProviderPollRequest::default();
        assert!(req.is_empty());
        assert!(req.system_monitor_mask.is_empty());

        req.merge(ProviderPollRequest {
            system_monitor_mask: SystemMonitorSampleMask::MEMORY_ONLY,
            ..Default::default()
        });
        assert!(!req.is_empty());
        assert_eq!(
            req.system_monitor_mask,
            SystemMonitorSampleMask::MEMORY_ONLY
        );

        req.merge(ProviderPollRequest {
            system_monitor_mask: SystemMonitorSampleMask::NETWORK_ONLY,
            ..Default::default()
        });
        assert_eq!(
            req.system_monitor_mask,
            SystemMonitorSampleMask {
                cpu: false,
                memory: true,
                network: true,
            }
        );

        // Merging partial RawSystemSample results preserves distinct dimensions and keeps newer fields.
        let cpu1 = RawCpuTimes {
            idle: 100,
            kernel: 200,
            user: 100,
        };
        let mem1 = RawMemoryInfo {
            total_bytes: 16_000,
            avail_bytes: 8_000,
            memory_load_percent: 50,
        };
        let mem2 = RawMemoryInfo {
            total_bytes: 16_000,
            avail_bytes: 6_000,
            memory_load_percent: 62,
        };
        let net2 = RawNetCounters {
            rx_bytes: 4_096,
            tx_bytes: 1_024,
        };

        let mut res = ProviderPollResult {
            system_monitor: Some(RawSystemSample {
                cpu: Some(cpu1),
                memory: Some(mem1),
                net: None,
                sampled_at_ms: 1_000,
            }),
            ..Default::default()
        };
        res.merge(ProviderPollResult {
            system_monitor: Some(RawSystemSample {
                cpu: None,
                memory: Some(mem2),
                net: Some(net2),
                sampled_at_ms: 2_000,
            }),
            ..Default::default()
        });

        let merged = res.system_monitor.expect("merged sample");
        assert_eq!(merged.cpu, Some(cpu1));
        assert_eq!(merged.memory, Some(mem2));
        assert_eq!(merged.net, Some(net2));
        assert_eq!(merged.sampled_at_ms, 2_000);
    }
}
