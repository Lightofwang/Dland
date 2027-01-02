//! Pure-local Windows system resource monitor provider (CPU, physical memory, and active
//! non-loopback network throughput) with fixed-capacity 30-point trend history.
//!
//! Uses only inbox Win32 APIs via the existing `windows` 0.62 crate:
//! - `GetSystemTimes` (CPU idle/kernel/user ticks)
//! - `GlobalMemoryStatusEx` (physical RAM used/total)
//! - `GetIfTable2` + `FreeMibTable` (64-bit interface RX/TX octets)
//!
//! Never initiates network requests, never collects process/window PII, and never persists
//! samples to disk.

use std::ops::{BitOr, BitOrAssign};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::{SystemMonitorCapsuleMetric, UiLanguage};
use dland_core::i18n::system_monitor_label;

use crate::IslandProvider;

/// Fixed ring-buffer capacity for 30-second trend sparklines in the expanded panel.
pub const SYSTEM_MONITOR_HISTORY_CAPACITY: usize = 30;

/// IANA interface type for software loopback (`IF_TYPE_SOFTWARE_LOOPBACK`).
pub const IF_TYPE_SOFTWARE_LOOPBACK: u32 = 24;
/// IANA interface type for encapsulation/tunnel virtual adapters (`IF_TYPE_TUNNEL`).
pub const IF_TYPE_TUNNEL: u32 = 131;

/// Maximum plausible elapsed gap between consecutive delta samples before treating the
/// interval as a sleep/wake or suspend resume and resetting the baseline (30 seconds).
const MAX_DELTA_ELAPSED_MS: u64 = 30_000;

/// Maximum plausible network throughput per direction (100 Gbps = 12.5 GB/s) used to guard
/// against driver counter glitches or NIC hot-plug spikes.
const MAX_PLAUSIBLE_BYTES_PER_SEC: u64 = 12_500_000_000;

/// Raw cumulative CPU tick counters from `GetSystemTimes` (100-nanosecond intervals).
/// Note: Win32 `kernel` time includes `idle` time.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RawCpuTimes {
    pub idle: u64,
    pub kernel: u64,
    pub user: u64,
}

/// Raw physical memory snapshot from `GlobalMemoryStatusEx`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RawMemoryInfo {
    pub total_bytes: u64,
    pub avail_bytes: u64,
    pub memory_load_percent: u8,
}

impl RawMemoryInfo {
    pub fn used_bytes(self) -> u64 {
        self.total_bytes.saturating_sub(self.avail_bytes)
    }

    pub fn used_percent(self) -> f32 {
        if self.total_bytes == 0 {
            return f32::from(self.memory_load_percent.min(100));
        }
        let used = self.used_bytes() as f64;
        let total = self.total_bytes as f64;
        ((used / total) * 100.0).clamp(0.0, 100.0) as f32
    }
}

/// Aggregated 64-bit network byte counters across active non-loopback, non-tunnel interfaces.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RawNetCounters {
    pub rx_bytes: u64,
    pub tx_bytes: u64,
}

/// Bitmask specifying which OS telemetry dimensions should be sampled on `"dland-poll-worker"`.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct SystemMonitorSampleMask {
    pub cpu: bool,
    pub memory: bool,
    pub network: bool,
}

impl SystemMonitorSampleMask {
    pub const NONE: Self = Self {
        cpu: false,
        memory: false,
        network: false,
    };
    pub const CPU_AND_MEMORY: Self = Self {
        cpu: true,
        memory: true,
        network: false,
    };
    pub const MEMORY_ONLY: Self = Self {
        cpu: false,
        memory: true,
        network: false,
    };
    pub const NETWORK_ONLY: Self = Self {
        cpu: false,
        memory: false,
        network: true,
    };
    pub const ALL: Self = Self {
        cpu: true,
        memory: true,
        network: true,
    };

    #[inline]
    pub const fn is_empty(self) -> bool {
        !self.cpu && !self.memory && !self.network
    }

    #[inline]
    pub const fn union(self, other: Self) -> Self {
        Self {
            cpu: self.cpu || other.cpu,
            memory: self.memory || other.memory,
            network: self.network || other.network,
        }
    }

    /// Returns the dimensions enabled in `self` that were NOT enabled in `prev`.
    #[inline]
    pub const fn newly_enabled(self, prev: Self) -> Self {
        Self {
            cpu: self.cpu && !prev.cpu,
            memory: self.memory && !prev.memory,
            network: self.network && !prev.network,
        }
    }

    /// Maps a collapsed pill capsule metric to the minimal set of OS dimensions required by
    /// [`format_capsule_metric`].
    #[inline]
    pub const fn for_capsule_metric(metric: SystemMonitorCapsuleMetric) -> Self {
        match metric {
            SystemMonitorCapsuleMetric::Off => Self::NONE,
            SystemMonitorCapsuleMetric::Cpu => Self::CPU_AND_MEMORY,
            SystemMonitorCapsuleMetric::Memory => Self::MEMORY_ONLY,
            SystemMonitorCapsuleMetric::Network => Self::NETWORK_ONLY,
        }
    }
}

impl BitOr for SystemMonitorSampleMask {
    type Output = Self;

    #[inline]
    fn bitor(self, rhs: Self) -> Self::Output {
        self.union(rhs)
    }
}

impl BitOrAssign for SystemMonitorSampleMask {
    #[inline]
    fn bitor_assign(&mut self, rhs: Self) {
        *self = self.union(rhs);
    }
}

/// Raw OS sample produced by `"dland-poll-worker"` and consumed by [`SystemMonitorProvider`].
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RawSystemSample {
    pub cpu: Option<RawCpuTimes>,
    pub memory: Option<RawMemoryInfo>,
    pub net: Option<RawNetCounters>,
    pub sampled_at_ms: u64,
}

/// Computed point-in-time system resource metrics ready for UI rendering.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SystemMonitorSnapshot {
    pub cpu_percent: f32,
    pub memory_percent: f32,
    pub memory_used_bytes: u64,
    pub memory_total_bytes: u64,
    pub net_rx_bytes_per_sec: u64,
    pub net_tx_bytes_per_sec: u64,
    /// `true` once at least one valid delta interval has been computed.
    pub has_valid_delta: bool,
}

impl Default for SystemMonitorSnapshot {
    fn default() -> Self {
        Self {
            cpu_percent: 0.0,
            memory_percent: 0.0,
            memory_used_bytes: 0,
            memory_total_bytes: 0,
            net_rx_bytes_per_sec: 0,
            net_tx_bytes_per_sec: 0,
            has_valid_delta: false,
        }
    }
}

/// Fixed-capacity O(1) ring buffer storing recent float samples (oldest-to-newest on read).
#[derive(Debug, Clone, PartialEq)]
pub struct FixedHistory<const N: usize> {
    buf: [f32; N],
    head: usize,
    len: usize,
}

impl<const N: usize> Default for FixedHistory<N> {
    fn default() -> Self {
        Self::new()
    }
}

impl<const N: usize> FixedHistory<N> {
    pub const fn new() -> Self {
        Self {
            buf: [0.0; N],
            head: 0,
            len: 0,
        }
    }

    pub fn push(&mut self, value: f32) {
        if N == 0 {
            return;
        }
        let clean = if value.is_finite() { value } else { 0.0 };
        if self.len < N {
            let idx = (self.head + self.len) % N;
            self.buf[idx] = clean;
            self.len += 1;
        } else {
            self.buf[self.head] = clean;
            self.head = (self.head + 1) % N;
        }
    }

    pub fn clear(&mut self) {
        self.head = 0;
        self.len = 0;
    }

    pub fn len(&self) -> usize {
        self.len
    }

    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    pub fn to_vec(&self) -> Vec<f32> {
        let mut out = Vec::with_capacity(self.len);
        for i in 0..self.len {
            out.push(self.buf[(self.head + i) % N]);
        }
        out
    }
}

/// Returns `true` when a `MIB_IF_ROW2` entry represents an active non-loopback, non-tunnel
/// interface suitable for host throughput aggregation.
pub fn is_countable_network_interface(
    if_type: u32,
    is_oper_up: bool,
    is_hardware_interface: bool,
    is_filter_interface: bool,
) -> bool {
    if !is_oper_up || is_filter_interface || !is_hardware_interface {
        return false;
    }
    !matches!(if_type, IF_TYPE_SOFTWARE_LOOPBACK | IF_TYPE_TUNNEL)
}

/// Computes CPU utilization percentage (`0.0..=100.0`) from two consecutive `GetSystemTimes`
/// samples, returning `None` on counter reset/wrap or zero elapsed ticks.
pub fn compute_cpu_percent(prev: RawCpuTimes, curr: RawCpuTimes) -> Option<f32> {
    let idle_d = curr.idle.checked_sub(prev.idle)?;
    let kernel_d = curr.kernel.checked_sub(prev.kernel)?;
    let user_d = curr.user.checked_sub(prev.user)?;
    let total_d = kernel_d.checked_add(user_d)?;
    if total_d == 0 {
        return None;
    }
    let busy_d = total_d.saturating_sub(idle_d);
    let pct = (busy_d as f64 / total_d as f64) * 100.0;
    Some(pct.clamp(0.0, 100.0) as f32)
}

/// Computes `(rx_bytes_per_sec, tx_bytes_per_sec)` from two consecutive 64-bit interface byte
/// counter snapshots, guarding against counter resets, NIC hot-plugs, sleep/wake gaps, and
/// impossible throughput spikes.
pub fn compute_net_rates(
    prev: RawNetCounters,
    curr: RawNetCounters,
    elapsed_ms: u64,
) -> Option<(u64, u64)> {
    if elapsed_ms == 0 || elapsed_ms > MAX_DELTA_ELAPSED_MS {
        return None;
    }
    let rx_delta = curr.rx_bytes.checked_sub(prev.rx_bytes)?;
    let tx_delta = curr.tx_bytes.checked_sub(prev.tx_bytes)?;

    let rx_bps = ((rx_delta as u128).saturating_mul(1_000) / u128::from(elapsed_ms)) as u64;
    let tx_bps = ((tx_delta as u128).saturating_mul(1_000) / u128::from(elapsed_ms)) as u64;

    if rx_bps > MAX_PLAUSIBLE_BYTES_PER_SEC || tx_bps > MAX_PLAUSIBLE_BYTES_PER_SEC {
        return None;
    }
    Some((rx_bps, tx_bps))
}

/// Formats a byte rate into a compact human-readable string (e.g. `0 B/s`, `420 KB/s`, `3.4 MB/s`).
pub fn format_rate_compact(bytes_per_sec: u64) -> String {
    const KB: f64 = 1024.0;
    const MB: f64 = 1024.0 * 1024.0;
    const GB: f64 = 1024.0 * 1024.0 * 1024.0;
    let v = bytes_per_sec as f64;
    if bytes_per_sec < 1024 {
        format!("{bytes_per_sec} B/s")
    } else if v < MB {
        let kb = v / KB;
        if kb >= 100.0 {
            format!("{kb:.0} KB/s")
        } else {
            format!("{kb:.1} KB/s")
        }
    } else if v < GB {
        let mb = v / MB;
        if mb >= 100.0 {
            format!("{mb:.0} MB/s")
        } else {
            format!("{mb:.1} MB/s")
        }
    } else {
        format!("{:.2} GB/s", v / GB)
    }
}

/// Formats a byte rate into an ultra-compact capsule token (e.g. `12K`, `3.4M`, `0B`).
pub fn format_rate_pill(bytes_per_sec: u64) -> String {
    const KB: f64 = 1024.0;
    const MB: f64 = 1024.0 * 1024.0;
    const GB: f64 = 1024.0 * 1024.0 * 1024.0;
    let v = bytes_per_sec as f64;
    if bytes_per_sec < 1024 {
        format!("{bytes_per_sec}B")
    } else if v < MB {
        let kb = v / KB;
        if kb >= 100.0 {
            format!("{kb:.0}K")
        } else {
            format!("{kb:.1}K")
        }
    } else if v < GB {
        let mb = v / MB;
        if mb >= 100.0 {
            format!("{mb:.0}M")
        } else {
            format!("{mb:.1}M")
        }
    } else {
        format!("{:.1}G", v / GB)
    }
}

/// Formats physical memory byte size in GiB (e.g. `12.4 GB`, `32.0 GB`).
pub fn format_memory_gb(bytes: u64) -> String {
    const GIB: f64 = 1024.0 * 1024.0 * 1024.0;
    let gb = bytes as f64 / GIB;
    if gb >= 100.0 {
        format!("{gb:.0} GB")
    } else {
        format!("{gb:.1} GB")
    }
}

/// Builds a compact top-capsule `(title, subtitle)` pair for the chosen capsule metric.
pub fn format_capsule_metric(
    snap: Option<&SystemMonitorSnapshot>,
    metric: SystemMonitorCapsuleMetric,
    lang: UiLanguage,
) -> (String, Option<String>) {
    let Some(s) = snap else {
        return (
            system_monitor_label(lang, "title").to_string(),
            Some(system_monitor_label(lang, "sampling").to_string()),
        );
    };
    match metric {
        SystemMonitorCapsuleMetric::Cpu | SystemMonitorCapsuleMetric::Off => (
            format!("CPU {:.0}%", s.cpu_percent.clamp(0.0, 100.0)),
            Some(format!(
                "{} {:.0}%",
                system_monitor_label(lang, "memory"),
                s.memory_percent.clamp(0.0, 100.0)
            )),
        ),
        SystemMonitorCapsuleMetric::Memory => (
            format!(
                "{} {:.0}%",
                system_monitor_label(lang, "memory"),
                s.memory_percent.clamp(0.0, 100.0)
            ),
            Some(format!(
                "{}/{}",
                format_memory_gb(s.memory_used_bytes),
                format_memory_gb(s.memory_total_bytes)
            )),
        ),
        SystemMonitorCapsuleMetric::Network => (
            format!("↓{}", format_rate_pill(s.net_rx_bytes_per_sec)),
            Some(format!("↑{}", format_rate_pill(s.net_tx_bytes_per_sec))),
        ),
    }
}

/// Stateful pure-Rust system resource monitor provider with 30-point trend ring buffers.
pub struct SystemMonitorProvider {
    running: bool,
    prev_cpu: Option<RawCpuTimes>,
    prev_net: Option<(RawNetCounters, u64)>,
    last: Option<SystemMonitorSnapshot>,
    cpu_history: FixedHistory<SYSTEM_MONITOR_HISTORY_CAPACITY>,
    memory_history: FixedHistory<SYSTEM_MONITOR_HISTORY_CAPACITY>,
    active: Option<IslandActivity>,
}

impl Default for SystemMonitorProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl SystemMonitorProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            prev_cpu: None,
            prev_net: None,
            last: None,
            cpu_history: FixedHistory::new(),
            memory_history: FixedHistory::new(),
            active: None,
        }
    }

    pub fn snapshot(&self) -> Option<&SystemMonitorSnapshot> {
        self.last.as_ref()
    }

    pub fn cpu_history(&self) -> Vec<f32> {
        self.cpu_history.to_vec()
    }

    pub fn memory_history(&self) -> Vec<f32> {
        self.memory_history.to_vec()
    }

    /// Resets differential baselines (called on hide/fullscreen resume or re-enable) so the
    /// first resumed sample establishes a clean baseline without emitting spike deltas.
    pub fn reset_baseline(&mut self) {
        self.prev_cpu = None;
        self.prev_net = None;
    }

    /// Selectively resets differential baselines for dimensions enabled in `mask` (e.g. when
    /// expanding the panel or switching capsule metrics introduces a previously unsampled
    /// differential dimension).
    pub fn reset_baseline_for_mask(&mut self, mask: SystemMonitorSampleMask) {
        if mask.cpu {
            self.prev_cpu = None;
        }
        if mask.network {
            self.prev_net = None;
        }
    }

    /// Clears all cached snapshots, baselines, and history buffers (called when module disabled).
    pub fn clear(&mut self) {
        self.prev_cpu = None;
        self.prev_net = None;
        self.last = None;
        self.cpu_history.clear();
        self.memory_history.clear();
        self.active = None;
    }

    /// Feeds a raw OS sample from `"dland-poll-worker"`, updates baselines and 30-point history,
    /// and returns `(snapshot, updated)` where `updated` is `true` iff the snapshot or history
    /// buffers actually changed.
    pub fn update_raw_sample_with_change(
        &mut self,
        raw: RawSystemSample,
        metric: SystemMonitorCapsuleMetric,
        lang: UiLanguage,
    ) -> (SystemMonitorSnapshot, bool) {
        let prev_last = self.last;
        let mut snap = prev_last.unwrap_or_default();
        let mut got_cpu_delta = false;
        let mut got_net_delta = false;
        let mut pushed_memory = false;

        if let Some(mem) = raw.memory {
            snap.memory_total_bytes = mem.total_bytes;
            snap.memory_used_bytes = mem.used_bytes();
            snap.memory_percent = mem.used_percent();
            self.memory_history.push(snap.memory_percent);
            pushed_memory = true;
        }

        if let Some(cpu) = raw.cpu {
            if let Some(prev) = self.prev_cpu
                && let Some(pct) = compute_cpu_percent(prev, cpu)
            {
                snap.cpu_percent = pct;
                got_cpu_delta = true;
                self.cpu_history.push(snap.cpu_percent);
            }
            self.prev_cpu = Some(cpu);
        }

        if let Some(net) = raw.net {
            if let Some((prev_net, prev_ms)) = self.prev_net {
                let elapsed = raw.sampled_at_ms.saturating_sub(prev_ms);
                if let Some((rx_bps, tx_bps)) = compute_net_rates(prev_net, net, elapsed) {
                    snap.net_rx_bytes_per_sec = rx_bps;
                    snap.net_tx_bytes_per_sec = tx_bps;
                    got_net_delta = true;
                } else {
                    // Counter reset, NIC hot-plug, or sleep gap: zero out transient spike.
                    snap.net_rx_bytes_per_sec = 0;
                    snap.net_tx_bytes_per_sec = 0;
                }
            }
            self.prev_net = Some((net, raw.sampled_at_ms));
        }

        if got_cpu_delta || got_net_delta {
            snap.has_valid_delta = true;
        }

        let updated =
            prev_last.is_none() || got_cpu_delta || pushed_memory || prev_last != Some(snap);
        self.last = Some(snap);

        let (title, subtitle) = format_capsule_metric(Some(&snap), metric, lang);
        let mut act = IslandActivity::new("sysmon:live", "system_monitor", title);
        act.priority = ActivityPriority::Low;
        act.glyph = "\u{E9D2}".to_string();
        act.subtitle = subtitle;
        self.active = Some(act);

        (snap, updated)
    }

    /// Feeds a raw OS sample from `"dland-poll-worker"`, updates baselines and 30-point history,
    /// and returns the latest [`SystemMonitorSnapshot`].
    pub fn update_raw_sample(
        &mut self,
        raw: RawSystemSample,
        metric: SystemMonitorCapsuleMetric,
        lang: UiLanguage,
    ) -> SystemMonitorSnapshot {
        self.update_raw_sample_with_change(raw, metric, lang).0
    }
}

impl IslandProvider for SystemMonitorProvider {
    fn id(&self) -> &'static str {
        "system_monitor"
    }

    fn start(&mut self) {
        self.running = true;
    }

    fn stop(&mut self) {
        self.running = false;
        self.reset_baseline();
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
    use std::ffi::c_void;
    use std::mem::size_of;

    use windows::Win32::Foundation::FILETIME;
    use windows::Win32::NetworkManagement::IpHelper::{FreeMibTable, GetIfTable2, MIB_IF_TABLE2};
    use windows::Win32::NetworkManagement::Ndis::IfOperStatusUp;
    use windows::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
    use windows::Win32::System::Threading::GetSystemTimes;

    use super::{
        RawCpuTimes, RawMemoryInfo, RawNetCounters, RawSystemSample, SystemMonitorSampleMask,
        is_countable_network_interface,
    };

    #[inline]
    fn filetime_to_u64(ft: FILETIME) -> u64 {
        (u64::from(ft.dwHighDateTime) << 32) | u64::from(ft.dwLowDateTime)
    }

    /// RAII guard ensuring `FreeMibTable` is always invoked for a table returned by `GetIfTable2`.
    struct MibTableGuard(*mut MIB_IF_TABLE2);

    impl Drop for MibTableGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                unsafe {
                    FreeMibTable(self.0 as *const c_void);
                }
            }
        }
    }

    /// Queries CPU idle/kernel/user times via `GetSystemTimes`.
    pub fn sample_cpu_times() -> Option<RawCpuTimes> {
        let mut idle = FILETIME::default();
        let mut kernel = FILETIME::default();
        let mut user = FILETIME::default();
        unsafe { GetSystemTimes(Some(&mut idle), Some(&mut kernel), Some(&mut user)) }.ok()?;
        Some(RawCpuTimes {
            idle: filetime_to_u64(idle),
            kernel: filetime_to_u64(kernel),
            user: filetime_to_u64(user),
        })
    }

    /// Queries physical memory usage via `GlobalMemoryStatusEx`.
    pub fn sample_memory_info() -> Option<RawMemoryInfo> {
        let mut status = MEMORYSTATUSEX {
            dwLength: size_of::<MEMORYSTATUSEX>() as u32,
            ..Default::default()
        };
        unsafe { GlobalMemoryStatusEx(&mut status) }.ok()?;
        Some(RawMemoryInfo {
            total_bytes: status.ullTotalPhys,
            avail_bytes: status.ullAvailPhys,
            memory_load_percent: status.dwMemoryLoad.min(100) as u8,
        })
    }

    /// Sums 64-bit RX/TX octets across active non-loopback, non-tunnel interfaces via
    /// `GetIfTable2` and frees the table with `FreeMibTable`.
    pub fn sample_net_counters() -> Option<RawNetCounters> {
        let mut table_ptr: *mut MIB_IF_TABLE2 = std::ptr::null_mut();
        let err = unsafe { GetIfTable2(&mut table_ptr) };
        if err.is_err() || table_ptr.is_null() {
            return None;
        }
        let _guard = MibTableGuard(table_ptr);

        let num_entries = unsafe { (*table_ptr).NumEntries as usize };
        let rows = unsafe {
            let first = std::ptr::addr_of!((*table_ptr).Table[0]);
            std::slice::from_raw_parts(first, num_entries)
        };

        let mut rx_bytes: u64 = 0;
        let mut tx_bytes: u64 = 0;
        for row in rows {
            let flags = row.InterfaceAndOperStatusFlags._bitfield;
            let is_hardware = (flags & 0x01) != 0;
            let is_filter = (flags & 0x02) != 0;
            let is_oper_up = row.OperStatus == IfOperStatusUp;
            if is_countable_network_interface(row.Type, is_oper_up, is_hardware, is_filter) {
                rx_bytes = rx_bytes.saturating_add(row.InOctets);
                tx_bytes = tx_bytes.saturating_add(row.OutOctets);
            }
        }
        Some(RawNetCounters { rx_bytes, tx_bytes })
    }

    /// Samples only the OS counters enabled in `mask` during one background worker pass.
    pub fn sample_raw_masked(sampled_at_ms: u64, mask: SystemMonitorSampleMask) -> RawSystemSample {
        RawSystemSample {
            cpu: if mask.cpu { sample_cpu_times() } else { None },
            memory: if mask.memory {
                sample_memory_info()
            } else {
                None
            },
            net: if mask.network {
                sample_net_counters()
            } else {
                None
            },
            sampled_at_ms,
        }
    }

    /// Samples CPU, memory, and network counters in one background worker pass.
    pub fn sample_raw(sampled_at_ms: u64) -> RawSystemSample {
        sample_raw_masked(sampled_at_ms, SystemMonitorSampleMask::ALL)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cpu_percent_computes_accurate_delta_and_guards_reset_or_zero() {
        // kernel includes idle:
        // prev: idle=1000, kernel=1500, user=500
        // curr: idle=1600 (+600), kernel=2300 (+800), user=700 (+200)
        // total = 800 + 200 = 1000, busy = 1000 - 600 = 400 -> 40.0%
        let prev = RawCpuTimes {
            idle: 1_000,
            kernel: 1_500,
            user: 500,
        };
        let curr = RawCpuTimes {
            idle: 1_600,
            kernel: 2_300,
            user: 700,
        };
        let pct = compute_cpu_percent(prev, curr).expect("valid cpu delta");
        assert!((pct - 40.0).abs() < 1e-4);

        // Zero total delta returns None.
        assert_eq!(compute_cpu_percent(curr, curr), None);

        // Counter reset / rollback returns None.
        assert_eq!(compute_cpu_percent(curr, prev), None);
    }

    #[test]
    fn network_interface_filter_excludes_loopback_tunnel_filter_and_down_nics() {
        // Active hardware Ethernet (IF_TYPE_ETHERNET_CSMACD = 6)
        assert!(is_countable_network_interface(6, true, true, false));
        // Active hardware Wi-Fi (IF_TYPE_IEEE80211 = 71)
        assert!(is_countable_network_interface(71, true, true, false));
        // Loopback excluded
        assert!(!is_countable_network_interface(
            IF_TYPE_SOFTWARE_LOOPBACK,
            true,
            true,
            false
        ));
        // Tunnel excluded
        assert!(!is_countable_network_interface(
            IF_TYPE_TUNNEL,
            true,
            true,
            false
        ));
        // Non-operational excluded
        assert!(!is_countable_network_interface(6, false, true, false));
        // Filter/virtual adapter excluded
        assert!(!is_countable_network_interface(6, true, true, true));
        assert!(!is_countable_network_interface(6, true, false, false));
    }

    #[test]
    fn network_rate_guards_counter_wrap_sleep_gap_and_spikes() {
        let prev = RawNetCounters {
            rx_bytes: 10_000,
            tx_bytes: 5_000,
        };
        let curr = RawNetCounters {
            rx_bytes: 110_000,
            tx_bytes: 30_000,
        };
        // Over 1000ms -> 100_000 B/s RX, 25_000 B/s TX
        assert_eq!(
            compute_net_rates(prev, curr, 1_000),
            Some((100_000, 25_000))
        );
        // Over 2000ms -> 50_000 B/s RX, 12_500 B/s TX
        assert_eq!(compute_net_rates(prev, curr, 2_000), Some((50_000, 12_500)));

        // Zero elapsed or sleep/wake gap (>30s) returns None.
        assert_eq!(compute_net_rates(prev, curr, 0), None);
        assert_eq!(
            compute_net_rates(prev, curr, MAX_DELTA_ELAPSED_MS + 1),
            None
        );

        // Counter reset / hot-plug negative delta returns None.
        assert_eq!(compute_net_rates(curr, prev, 1_000), None);

        // Impossible spike (>100 Gbps) returns None.
        let spike = RawNetCounters {
            rx_bytes: prev.rx_bytes + MAX_PLAUSIBLE_BYTES_PER_SEC + 10_000,
            tx_bytes: prev.tx_bytes,
        };
        assert_eq!(compute_net_rates(prev, spike, 1_000), None);
    }

    #[test]
    fn provider_skips_first_baseline_tracks_30_point_ring_buffer_and_resets_cleanly() {
        let mut prov = SystemMonitorProvider::new();
        prov.start();
        assert_eq!(prov.id(), "system_monitor");
        assert!(prov.peek().is_none());

        let total_mem = 16 * 1024 * 1024 * 1024u64;
        let avail_mem = 8 * 1024 * 1024 * 1024u64;

        // First sample establishes baseline: memory is populated, delta is not yet valid.
        let s0 = prov.update_raw_sample(
            RawSystemSample {
                cpu: Some(RawCpuTimes {
                    idle: 1_000,
                    kernel: 2_000,
                    user: 1_000,
                }),
                memory: Some(RawMemoryInfo {
                    total_bytes: total_mem,
                    avail_bytes: avail_mem,
                    memory_load_percent: 50,
                }),
                net: Some(RawNetCounters {
                    rx_bytes: 1_000,
                    tx_bytes: 500,
                }),
                sampled_at_ms: 1_000,
            },
            SystemMonitorCapsuleMetric::Cpu,
            UiLanguage::Zh,
        );
        assert!(!s0.has_valid_delta);
        assert!((s0.memory_percent - 50.0).abs() < 1e-3);
        assert!(prov.cpu_history().is_empty());

        // Push 35 valid delta samples -> ring buffer caps at 30 and keeps newest 30.
        for i in 1..=35u64 {
            let idle = 1_000 + i * 500;
            let kernel = 2_000 + i * 750;
            let user = 1_000 + i * 250;
            let snap = prov.update_raw_sample(
                RawSystemSample {
                    cpu: Some(RawCpuTimes { idle, kernel, user }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_mem,
                        memory_load_percent: 50,
                    }),
                    net: Some(RawNetCounters {
                        rx_bytes: 1_000 + i * 2048,
                        tx_bytes: 500 + i * 1024,
                    }),
                    sampled_at_ms: 1_000 + i * 1_000,
                },
                SystemMonitorCapsuleMetric::Network,
                UiLanguage::En,
            );
            assert!(snap.has_valid_delta);
            assert!((snap.cpu_percent - 50.0).abs() < 1e-3);
            assert_eq!(snap.net_rx_bytes_per_sec, 2048);
            assert_eq!(snap.net_tx_bytes_per_sec, 1024);
        }
        assert_eq!(prov.cpu_history().len(), SYSTEM_MONITOR_HISTORY_CAPACITY);
        assert_eq!(prov.memory_history().len(), SYSTEM_MONITOR_HISTORY_CAPACITY);
        assert!(prov.peek().is_some());

        // Resume baseline reset: next sample after reset does not spike even with huge jump.
        prov.reset_baseline();
        let after_resume = prov.update_raw_sample(
            RawSystemSample {
                cpu: Some(RawCpuTimes {
                    idle: 999_999,
                    kernel: 9_999_999,
                    user: 9_999_999,
                }),
                memory: Some(RawMemoryInfo {
                    total_bytes: total_mem,
                    avail_bytes: avail_mem,
                    memory_load_percent: 50,
                }),
                net: Some(RawNetCounters {
                    rx_bytes: 999_999_999,
                    tx_bytes: 999_999_999,
                }),
                sampled_at_ms: 500_000,
            },
            SystemMonitorCapsuleMetric::Memory,
            UiLanguage::Zh,
        );
        // Preserves previous smooth values while establishing new baseline.
        assert!((after_resume.cpu_percent - 50.0).abs() < 1e-3);

        prov.stop();
        assert!(prov.peek().is_none());
        prov.clear();
        assert!(prov.snapshot().is_none());
        assert!(prov.cpu_history().is_empty());
    }

    #[test]
    fn formatting_helpers_cover_all_units_and_capsule_modes() {
        assert_eq!(format_rate_compact(0), "0 B/s");
        assert_eq!(format_rate_compact(512), "512 B/s");
        assert_eq!(format_rate_compact(1536), "1.5 KB/s");
        assert_eq!(format_rate_compact(200 * 1024), "200 KB/s");
        assert_eq!(format_rate_compact(3 * 1024 * 1024), "3.0 MB/s");
        assert_eq!(format_rate_compact(150 * 1024 * 1024), "150 MB/s");
        assert_eq!(format_rate_compact(2 * 1024 * 1024 * 1024), "2.00 GB/s");

        assert_eq!(format_rate_pill(0), "0B");
        assert_eq!(format_rate_pill(1536), "1.5K");
        assert_eq!(format_rate_pill(250 * 1024), "250K");
        assert_eq!(format_rate_pill(5 * 1024 * 1024), "5.0M");
        assert_eq!(format_rate_pill(120 * 1024 * 1024), "120M");
        assert_eq!(format_rate_pill(2 * 1024 * 1024 * 1024), "2.0G");

        assert_eq!(format_memory_gb(16 * 1024 * 1024 * 1024), "16.0 GB");
        assert_eq!(format_memory_gb(128 * 1024 * 1024 * 1024), "128 GB");

        let (t_none, sub_none) =
            format_capsule_metric(None, SystemMonitorCapsuleMetric::Cpu, UiLanguage::En);
        assert_eq!(t_none, "System Monitor");
        assert_eq!(sub_none.as_deref(), Some("Sampling..."));

        let snap = SystemMonitorSnapshot {
            cpu_percent: 37.4,
            memory_percent: 62.5,
            memory_used_bytes: 10 * 1024 * 1024 * 1024,
            memory_total_bytes: 16 * 1024 * 1024 * 1024,
            net_rx_bytes_per_sec: 2 * 1024 * 1024,
            net_tx_bytes_per_sec: 512 * 1024,
            has_valid_delta: true,
        };
        let (t_cpu, sub_cpu) =
            format_capsule_metric(Some(&snap), SystemMonitorCapsuleMetric::Cpu, UiLanguage::En);
        assert_eq!(t_cpu, "CPU 37%");
        assert_eq!(sub_cpu.as_deref(), Some("Memory 62%"));

        let (t_mem, sub_mem) = format_capsule_metric(
            Some(&snap),
            SystemMonitorCapsuleMetric::Memory,
            UiLanguage::Zh,
        );
        assert_eq!(t_mem, "内存 62%");
        assert_eq!(sub_mem.as_deref(), Some("10.0 GB/16.0 GB"));

        let (t_net, sub_net) = format_capsule_metric(
            Some(&snap),
            SystemMonitorCapsuleMetric::Network,
            UiLanguage::En,
        );
        assert_eq!(t_net, "↓2.0M");
        assert_eq!(sub_net.as_deref(), Some("↑512K"));
    }

    #[test]
    fn sample_mask_merge_empty_newly_enabled_and_capsule_presets() {
        assert!(SystemMonitorSampleMask::NONE.is_empty());
        assert_eq!(
            SystemMonitorSampleMask::default(),
            SystemMonitorSampleMask::NONE
        );
        assert!(!SystemMonitorSampleMask::CPU_AND_MEMORY.is_empty());
        assert!(!SystemMonitorSampleMask::MEMORY_ONLY.is_empty());
        assert!(!SystemMonitorSampleMask::NETWORK_ONLY.is_empty());
        assert!(!SystemMonitorSampleMask::ALL.is_empty());

        assert_eq!(
            SystemMonitorSampleMask::for_capsule_metric(SystemMonitorCapsuleMetric::Off),
            SystemMonitorSampleMask::NONE
        );
        assert_eq!(
            SystemMonitorSampleMask::for_capsule_metric(SystemMonitorCapsuleMetric::Cpu),
            SystemMonitorSampleMask::CPU_AND_MEMORY
        );
        assert_eq!(
            SystemMonitorSampleMask::for_capsule_metric(SystemMonitorCapsuleMetric::Memory),
            SystemMonitorSampleMask::MEMORY_ONLY
        );
        assert_eq!(
            SystemMonitorSampleMask::for_capsule_metric(SystemMonitorCapsuleMetric::Network),
            SystemMonitorSampleMask::NETWORK_ONLY
        );

        let combined =
            SystemMonitorSampleMask::CPU_AND_MEMORY | SystemMonitorSampleMask::NETWORK_ONLY;
        assert_eq!(combined, SystemMonitorSampleMask::ALL);

        let mut acc = SystemMonitorSampleMask::MEMORY_ONLY;
        acc |= SystemMonitorSampleMask::NETWORK_ONLY;
        assert_eq!(
            acc,
            SystemMonitorSampleMask {
                cpu: false,
                memory: true,
                network: true,
            }
        );

        assert_eq!(
            SystemMonitorSampleMask::ALL.newly_enabled(SystemMonitorSampleMask::CPU_AND_MEMORY),
            SystemMonitorSampleMask::NETWORK_ONLY
        );
        assert_eq!(
            SystemMonitorSampleMask::MEMORY_ONLY
                .newly_enabled(SystemMonitorSampleMask::CPU_AND_MEMORY),
            SystemMonitorSampleMask::NONE
        );
        assert_eq!(
            SystemMonitorSampleMask::CPU_AND_MEMORY
                .newly_enabled(SystemMonitorSampleMask::MEMORY_ONLY),
            SystemMonitorSampleMask {
                cpu: true,
                memory: false,
                network: false,
            }
        );
    }

    #[test]
    fn partial_samples_preserve_histories_and_selective_baseline_reset_avoids_spikes() {
        let mut prov = SystemMonitorProvider::new();
        prov.start();

        let total_mem = 16 * 1024 * 1024 * 1024u64;
        let avail_mem = 8 * 1024 * 1024 * 1024u64;

        // Memory-only sample: pushes memory_history, leaves cpu_history empty.
        let (s_mem, updated_mem) = prov.update_raw_sample_with_change(
            RawSystemSample {
                cpu: None,
                memory: Some(RawMemoryInfo {
                    total_bytes: total_mem,
                    avail_bytes: avail_mem,
                    memory_load_percent: 50,
                }),
                net: None,
                sampled_at_ms: 1_000,
            },
            SystemMonitorCapsuleMetric::Memory,
            UiLanguage::En,
        );
        assert!(updated_mem);
        assert!(!s_mem.has_valid_delta);
        assert!(prov.cpu_history().is_empty());
        assert_eq!(prov.memory_history().len(), 1);

        // Network-only samples: compute rate delta, never push stale values into CPU or memory histories.
        let (_, _) = prov.update_raw_sample_with_change(
            RawSystemSample {
                cpu: None,
                memory: None,
                net: Some(RawNetCounters {
                    rx_bytes: 1_000,
                    tx_bytes: 500,
                }),
                sampled_at_ms: 2_000,
            },
            SystemMonitorCapsuleMetric::Network,
            UiLanguage::En,
        );
        let (s_net, updated_net) = prov.update_raw_sample_with_change(
            RawSystemSample {
                cpu: None,
                memory: None,
                net: Some(RawNetCounters {
                    rx_bytes: 11_000,
                    tx_bytes: 3_500,
                }),
                sampled_at_ms: 3_000,
            },
            SystemMonitorCapsuleMetric::Network,
            UiLanguage::En,
        );
        assert!(updated_net);
        assert!(s_net.has_valid_delta);
        assert_eq!(s_net.net_rx_bytes_per_sec, 10_000);
        assert_eq!(s_net.net_tx_bytes_per_sec, 3_000);
        assert!(prov.cpu_history().is_empty());
        assert_eq!(prov.memory_history().len(), 1);

        // Empty no-op sample after snapshot exists reports updated == false.
        let (_, updated_noop) = prov.update_raw_sample_with_change(
            RawSystemSample {
                cpu: None,
                memory: None,
                net: None,
                sampled_at_ms: 3_500,
            },
            SystemMonitorCapsuleMetric::Network,
            UiLanguage::En,
        );
        assert!(!updated_noop);

        // Seed CPU baseline, then selectively reset only network baseline (e.g. switching Cpu -> All).
        prov.update_raw_sample(
            RawSystemSample {
                cpu: Some(RawCpuTimes {
                    idle: 1_000,
                    kernel: 2_000,
                    user: 1_000,
                }),
                memory: None,
                net: None,
                sampled_at_ms: 4_000,
            },
            SystemMonitorCapsuleMetric::Cpu,
            UiLanguage::En,
        );
        prov.reset_baseline_for_mask(SystemMonitorSampleMask::NETWORK_ONLY);

        // Next full sample: CPU delta succeeds smoothly (prev_cpu preserved), while network
        // establishes a fresh baseline without emitting a spike from the huge counter jump.
        let s_after = prov.update_raw_sample(
            RawSystemSample {
                cpu: Some(RawCpuTimes {
                    idle: 1_500,
                    kernel: 2_750,
                    user: 1_250,
                }),
                memory: None,
                net: Some(RawNetCounters {
                    rx_bytes: 500_000_000,
                    tx_bytes: 500_000_000,
                }),
                sampled_at_ms: 5_000,
            },
            SystemMonitorCapsuleMetric::Cpu,
            UiLanguage::En,
        );
        assert!((s_after.cpu_percent - 50.0).abs() < 1e-3);
        assert_eq!(prov.cpu_history().len(), 1);
        // Network rate stayed at previous smooth value (10_000 / 3_000), not spiked.
        assert_eq!(s_after.net_rx_bytes_per_sec, 10_000);
        assert_eq!(s_after.net_tx_bytes_per_sec, 3_000);

        // Following network sample computes delta cleanly from the new baseline.
        let s_net2 = prov.update_raw_sample(
            RawSystemSample {
                cpu: None,
                memory: None,
                net: Some(RawNetCounters {
                    rx_bytes: 500_004_096,
                    tx_bytes: 500_002_048,
                }),
                sampled_at_ms: 6_000,
            },
            SystemMonitorCapsuleMetric::Network,
            UiLanguage::En,
        );
        assert_eq!(s_net2.net_rx_bytes_per_sec, 4_096);
        assert_eq!(s_net2.net_tx_bytes_per_sec, 2_048);
    }
}
