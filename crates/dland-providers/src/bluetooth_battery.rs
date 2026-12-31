//! Standard Windows Bluetooth device battery provider.
//!
//! Queries paired and currently connected Bluetooth devices (headphones, mice,
//! keyboards, gamepads, etc.) through Windows native PnP device properties
//! (`DEVPKEY_Bluetooth_Battery` = `{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2`)
//! via `SetupAPI` without any BLE advertisement scanning or third-party crates.
//!
//! Privacy guarantee: raw Bluetooth addresses and PnP container IDs are only
//! used transiently in memory for deduplication and are never persisted to disk.

use std::collections::{BTreeMap, HashMap, HashSet};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

/// Low-battery warning threshold (inclusive).
pub const BT_LOW_BATTERY_PERCENT: u8 = 20;
/// Critical-battery warning threshold (inclusive).
pub const BT_CRITICAL_BATTERY_PERCENT: u8 = 10;
/// Hysteresis threshold above which low/critical alerts re-arm.
pub const BT_ALERT_RESET_PERCENT: u8 = 25;

/// Broad icon category for a connected Bluetooth peripheral.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum BluetoothDeviceKind {
    Headphones,
    Mouse,
    Keyboard,
    Gamepad,
    Generic,
}

impl BluetoothDeviceKind {
    /// Segoe Fluent / MDL2 icon glyph matching the device category.
    pub fn glyph(self) -> &'static str {
        match self {
            Self::Headphones => "\u{E7F6}", // Headphone
            Self::Mouse => "\u{E962}",      // Mouse
            Self::Keyboard => "\u{E765}",   // KeyboardClassic
            Self::Gamepad => "\u{E7FC}",    // Game
            Self::Generic => "\u{E702}",    // Bluetooth
        }
    }

    pub fn label(self, lang: UiLanguage) -> &'static str {
        match (lang, self) {
            (UiLanguage::Zh, Self::Headphones) => "蓝牙耳机",
            (UiLanguage::Zh, Self::Mouse) => "蓝牙鼠标",
            (UiLanguage::Zh, Self::Keyboard) => "蓝牙键盘",
            (UiLanguage::Zh, Self::Gamepad) => "蓝牙手柄",
            (UiLanguage::Zh, Self::Generic) => "蓝牙设备",
            (UiLanguage::En, Self::Headphones) => "Bluetooth Audio",
            (UiLanguage::En, Self::Mouse) => "Bluetooth Mouse",
            (UiLanguage::En, Self::Keyboard) => "Bluetooth Keyboard",
            (UiLanguage::En, Self::Gamepad) => "Bluetooth Controller",
            (UiLanguage::En, Self::Generic) => "Bluetooth Device",
        }
    }
}

/// Raw PnP device node observation collected from Windows `SetupAPI`.
///
/// Kept platform-independent so deduplication, connection filtering, battery
/// validation, and device classification are thoroughly unit-tested on Linux
/// and Windows alike.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RawBluetoothNode {
    /// Normalized `DEVPKEY_Device_ContainerId` GUID string (when non-zero).
    pub container_id: Option<String>,
    /// PnP device instance ID (e.g. `BTHENUM\DEV_AABBCCDDEEFF\...`).
    pub instance_id: String,
    /// `DEVPKEY_Device_FriendlyName`.
    pub friendly_name: Option<String>,
    /// `DEVPKEY_Device_DeviceDesc`.
    pub device_desc: Option<String>,
    /// `DEVPKEY_Device_Class` (e.g. `Bluetooth`, `AudioEndpoint`, `Mouse`, `Keyboard`).
    pub device_class: Option<String>,
    /// `DEVPKEY_Bluetooth_ClassOfDevice` (24-bit Bluetooth CoD).
    pub class_of_device: Option<u32>,
    /// `DEVPKEY_Device_IsConnected` (`None` if the devnode does not expose this property).
    pub is_connected: Option<bool>,
    /// Whether the devnode was enumerated with `DIGCF_PRESENT`.
    pub is_present: bool,
    /// Whether `DN_STARTED` is set in `DEVPKEY_Device_DevNodeStatus`.
    pub is_started: bool,
    /// Raw `DEVPKEY_Bluetooth_Battery` reading (`0..=100` valid; `>100` invalid).
    pub battery_percent: Option<u8>,
}

/// Normalized, connected Bluetooth device with a valid battery reading.
///
/// Only held in memory; never persisted to configuration or disk.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct BluetoothBatteryDevice {
    /// Ephemeral in-memory key for tracking connect/low-battery transitions.
    pub dedup_key: String,
    /// Cleaned user-facing display name.
    pub name: String,
    /// Detected device category for icon selection.
    pub kind: BluetoothDeviceKind,
    /// Battery percentage guaranteed to be in `0..=100`.
    pub battery_percent: u8,
}

impl BluetoothBatteryDevice {
    pub fn is_low(&self) -> bool {
        self.battery_percent <= BT_LOW_BATTERY_PERCENT
    }

    pub fn is_critical(&self) -> bool {
        self.battery_percent <= BT_CRITICAL_BATTERY_PERCENT
    }
}

/// Transient event emitted when a Bluetooth device connects or hits low battery.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum BluetoothBatteryEvent {
    Connected {
        name: String,
        kind: BluetoothDeviceKind,
        percent: u8,
    },
    LowBattery {
        name: String,
        kind: BluetoothDeviceKind,
        percent: u8,
    },
    CriticalBattery {
        name: String,
        kind: BluetoothDeviceKind,
        percent: u8,
    },
}

const ZERO_GUID: &str = "00000000-0000-0000-0000-000000000000";

/// Returns `true` when `s` is a non-empty, non-zero container GUID string.
fn normalize_container_id(raw: Option<&str>) -> Option<String> {
    let trimmed = raw?.trim().trim_matches(|c| c == '{' || c == '}');
    if trimmed.is_empty() || trimmed.eq_ignore_ascii_case(ZERO_GUID) {
        return None;
    }
    Some(trimmed.to_ascii_lowercase())
}

/// Extracts a 12-hex-digit Bluetooth address from common Windows PnP instance IDs
/// (e.g. `BTHENUM\DEV_AABBCCDDEEFF\...`, `BTHLE\DEV_112233445566\...`,
/// `BTHLEDEVICE\{0000180F-...}_DEV_VID&..._AABBCCDDEEFF\...`,
/// `BTHENUM\{0000111E-...}\7&1234&0&AABBCCDDEEFF_C00000000`).
pub fn extract_bt_address_from_instance_id(instance_id: &str) -> Option<String> {
    let upper = instance_id.to_ascii_uppercase();
    if let Some(pos) = upper.find("DEV_") {
        let rest = &upper[pos + 4..];
        let hex: String = rest
            .chars()
            .take(12)
            .take_while(|c| c.is_ascii_hexdigit())
            .collect();
        if hex.len() == 12 && hex != "000000000000" {
            return Some(hex);
        }
    }
    // Fallback: look for `&<12-hex>_` or `&<12-hex>` segment in instance path.
    for seg in upper.split(['\\', '&', '_', '#']) {
        if seg.len() == 12 && seg.chars().all(|c| c.is_ascii_hexdigit()) && seg != "000000000000" {
            return Some(seg.to_string());
        }
    }
    None
}

/// Strips noisy Windows Bluetooth profile suffixes from a PnP friendly name.
pub fn clean_bluetooth_device_name(raw: &str) -> String {
    let mut name = raw.trim().to_string();
    if name.is_empty() {
        return name;
    }
    const SUFFIXES: &[&str] = &[
        " Hands-Free AG Audio",
        " Hands-Free AG",
        " Hands-Free Audio",
        " Hands-Free",
        " Stereo",
        " Avrcp Transport",
        " AVRCP Transport",
        " Battery Service",
        " Device Information Service",
    ];
    loop {
        let mut stripped = false;
        for suffix in SUFFIXES {
            if name.len() > suffix.len() {
                let tail = &name[name.len() - suffix.len()..];
                if tail.eq_ignore_ascii_case(suffix) {
                    name.truncate(name.len() - suffix.len());
                    name = name.trim_end_matches([' ', '-', '·']).to_string();
                    stripped = true;
                    break;
                }
            }
        }
        if !stripped {
            break;
        }
    }
    name.trim().to_string()
}

/// Returns `true` for generic Windows driver/service descriptions that should yield
/// to a real user-facing device name from a sibling PnP node.
pub fn is_generic_pnp_node_name(name: &str) -> bool {
    let lower = name.trim().to_ascii_lowercase();
    if lower.is_empty() {
        return true;
    }
    const GENERIC_EXACT: &[&str] = &[
        "bluetooth device",
        "bluetooth peripheral device",
        "bluetooth le device",
        "bluetooth le generic attribute service",
        "bluetooth low energy gatt compliant hid device",
        "microsoft bluetooth hands-free profile audiogateway role",
        "microsoft bluetooth avrcp transport driver",
        "microsoft bluetooth a2dp source",
        "battery service",
        "hid-compliant mouse",
        "hid-compliant consumer control device",
        "hid keyboard device",
    ];
    if GENERIC_EXACT.contains(&lower.as_str()) {
        return true;
    }
    lower.starts_with("bluetooth device (")
        || lower.starts_with("microsoft bluetooth ")
        || lower.starts_with("bluetooth low energy gatt")
}

/// Classifies a Bluetooth peripheral's icon category from its 24-bit Class of Device (CoD),
/// Windows PnP device class, and display name.
pub fn classify_device_kind(
    class_of_device: Option<u32>,
    device_class: Option<&str>,
    name: &str,
) -> BluetoothDeviceKind {
    // 1. Standard Bluetooth SIG Class of Device (CoD) bitfield.
    if let Some(cod) = class_of_device
        && cod != 0
    {
        let major = (cod >> 8) & 0x1F;
        let minor = (cod >> 2) & 0x3F;
        match major {
            // Audio/Video (headsets, headphones, earbuds, speakers)
            0x04 => return BluetoothDeviceKind::Headphones,
            // Peripheral (keyboard, mouse, gamepad/joystick)
            0x05 => {
                let low = minor & 0x0F;
                if matches!(low, 0x01 | 0x02) {
                    return BluetoothDeviceKind::Gamepad;
                }
                let high = minor & 0x30;
                if high == 0x20 {
                    return BluetoothDeviceKind::Mouse;
                }
                if high == 0x10 || high == 0x30 {
                    return BluetoothDeviceKind::Keyboard;
                }
            }
            _ => {}
        }
    }

    // 2. Display name keywords (works well for BLE peripherals that omit Classic CoD).
    let lower = name.to_ascii_lowercase();
    if contains_any(
        &lower,
        &[
            "headphone",
            "headset",
            "earbud",
            "earphone",
            "airpods",
            "buds",
            "pods",
            "wh-1000",
            "wf-1000",
            "qc35",
            "qc45",
            "quietcomfort",
            "momentum",
            "freebuds",
            "encofree",
            "beats",
            "jabra",
            "耳机",
            "耳麦",
        ],
    ) {
        return BluetoothDeviceKind::Headphones;
    }
    if contains_any(
        &lower,
        &[
            "mouse",
            "mx master",
            "mx anywhere",
            "mx vertical",
            "lift",
            "trackball",
            "deathadder",
            "viper",
            "basilisk",
            "superlight",
            "g pro",
            "magic mouse",
            "鼠标",
        ],
    ) {
        return BluetoothDeviceKind::Mouse;
    }
    if contains_any(
        &lower,
        &[
            "keyboard",
            "keychron",
            "hhkb",
            "mx keys",
            "mx mechanical",
            "nuphy",
            "filco",
            "leopold",
            "kbd",
            "magic keyboard",
            "键盘",
        ],
    ) {
        return BluetoothDeviceKind::Keyboard;
    }
    if contains_any(
        &lower,
        &[
            "gamepad",
            "controller",
            "xbox",
            "dualsense",
            "dualshock",
            "joy-con",
            "pro controller",
            "8bitdo",
            "手柄",
        ],
    ) {
        return BluetoothDeviceKind::Gamepad;
    }

    // 3. Windows PnP Device Class fallback.
    if let Some(cls) = device_class {
        let cls_lower = cls.trim().to_ascii_lowercase();
        match cls_lower.as_str() {
            "mouse" => return BluetoothDeviceKind::Mouse,
            "keyboard" => return BluetoothDeviceKind::Keyboard,
            "audioendpoint" | "media" => return BluetoothDeviceKind::Headphones,
            "xboxcomposite" => return BluetoothDeviceKind::Gamepad,
            _ => {}
        }
    }

    BluetoothDeviceKind::Generic
}

fn contains_any(haystack: &str, needles: &[&str]) -> bool {
    needles.iter().any(|n| haystack.contains(n))
}

/// Truncates a device name to at most `max_chars` Unicode scalar values, appending `"…"`
/// when truncated so long Bluetooth names never overflow pills or panel rows.
pub fn truncate_device_name(name: &str, max_chars: usize) -> String {
    let trimmed = name.trim();
    if max_chars == 0 {
        return String::new();
    }
    let count = trimmed.chars().count();
    if count <= max_chars {
        return trimmed.to_string();
    }
    if max_chars == 1 {
        return "…".to_string();
    }
    let mut out: String = trimmed.chars().take(max_chars - 1).collect();
    while out.ends_with(' ') {
        out.pop();
    }
    out.push('…');
    out
}

/// Deduplicates, filters, classifies, and stably sorts raw Windows PnP Bluetooth nodes
/// into a clean list of currently connected devices with valid `0..=100` battery readings.
pub fn normalize_bluetooth_devices(nodes: &[RawBluetoothNode]) -> Vec<BluetoothBatteryDevice> {
    let mut groups: BTreeMap<String, Vec<&RawBluetoothNode>> = BTreeMap::new();

    for node in nodes {
        let key = if let Some(cid) = normalize_container_id(node.container_id.as_deref()) {
            format!("cid:{cid}")
        } else if let Some(addr) = extract_bt_address_from_instance_id(&node.instance_id) {
            format!("addr:{addr}")
        } else {
            let fallback_name = node
                .friendly_name
                .as_deref()
                .or(node.device_desc.as_deref())
                .map(clean_bluetooth_device_name)
                .unwrap_or_default();
            if fallback_name.is_empty() || is_generic_pnp_node_name(&fallback_name) {
                continue;
            }
            format!("name:{}", fallback_name.to_ascii_lowercase())
        };
        groups.entry(key).or_default().push(node);
    }

    let mut devices: Vec<BluetoothBatteryDevice> = Vec::new();
    let mut seen_names: HashSet<String> = HashSet::new();

    for (key, group) in groups {
        // 1. Connection status check:
        //    - Any node explicitly reporting connected == true -> connected.
        //    - Else if any node explicitly reports connected == false -> disconnected (skip).
        //    - Else fall back to present && started on at least one node.
        let has_explicit_connected = group.iter().any(|n| n.is_connected == Some(true));
        let has_explicit_disconnected = group.iter().any(|n| n.is_connected == Some(false));
        let has_active_present = group.iter().any(|n| n.is_present && n.is_started);

        let connected = if has_explicit_connected {
            true
        } else if has_explicit_disconnected {
            false
        } else {
            has_active_present
        };
        if !connected {
            continue;
        }

        // 2. Valid battery percentage (0..=100). Prefer reading from explicitly connected /
        //    started node when multiple nodes in the same container report battery.
        let battery_percent = group
            .iter()
            .filter_map(|n| {
                let pct = n.battery_percent?;
                if pct > 100 {
                    return None;
                }
                let rank = match (n.is_connected, n.is_started) {
                    (Some(true), true) => 0u8,
                    (Some(true), false) => 1u8,
                    (None, true) => 2u8,
                    _ => 3u8,
                };
                Some((rank, pct))
            })
            .min_by_key(|&(rank, pct)| (rank, pct))
            .map(|(_, pct)| pct);

        let Some(battery_percent) = battery_percent else {
            continue;
        };

        // 3. Pick cleanest user-facing device name across sibling nodes.
        let mut best_name: Option<(u8, usize, String)> = None;
        for n in &group {
            for (src_rank, raw) in [
                (0u8, n.friendly_name.as_deref()),
                (2u8, n.device_desc.as_deref()),
            ] {
                let Some(raw) = raw else {
                    continue;
                };
                let cleaned = clean_bluetooth_device_name(raw);
                if cleaned.is_empty() {
                    continue;
                }
                let generic_penalty = if is_generic_pnp_node_name(&cleaned) {
                    4u8
                } else {
                    0u8
                };
                let candidate = (src_rank + generic_penalty, cleaned.chars().count(), cleaned);
                let replace = match &best_name {
                    None => true,
                    Some(cur) => (candidate.0, candidate.1, &candidate.2) < (cur.0, cur.1, &cur.2),
                };
                if replace {
                    best_name = Some(candidate);
                }
            }
        }
        let name = best_name
            .map(|(_, _, s)| s)
            .unwrap_or_else(|| "Bluetooth Device".to_string());

        // 4. Classify icon category using CoD + device classes + resolved name.
        let cod = group
            .iter()
            .find_map(|n| n.class_of_device.filter(|&c| c != 0));
        let mut kind = classify_device_kind(cod, None, &name);
        if kind == BluetoothDeviceKind::Generic {
            for n in &group {
                let k = classify_device_kind(n.class_of_device, n.device_class.as_deref(), &name);
                if k != BluetoothDeviceKind::Generic {
                    kind = k;
                    break;
                }
            }
        }

        // Secondary dedup guard: if two distinct container IDs somehow resolved to the exact
        // same non-generic display name and identical battery level, keep one entry.
        let dedup_name_sig = format!("{}|{}", name.to_ascii_lowercase(), battery_percent);
        if !is_generic_pnp_node_name(&name) && !seen_names.insert(dedup_name_sig) {
            continue;
        }

        devices.push(BluetoothBatteryDevice {
            dedup_key: key,
            name,
            kind,
            battery_percent,
        });
    }

    // Stable sort: lowest battery first (most actionable), then alphabetical by name.
    devices.sort_by(|a, b| {
        a.battery_percent
            .cmp(&b.battery_percent)
            .then_with(|| {
                a.name
                    .to_ascii_lowercase()
                    .cmp(&b.name.to_ascii_lowercase())
            })
            .then_with(|| a.name.cmp(&b.name))
            .then_with(|| a.dedup_key.cmp(&b.dedup_key))
    });

    devices
}

/// Formats a compact bilingual summary line for Bluetooth devices (e.g. `"2 台已连接蓝牙设备"`).
pub fn format_bluetooth_section_title(count: usize, lang: UiLanguage) -> String {
    match lang {
        UiLanguage::Zh => format!("蓝牙设备电量 · {count}"),
        UiLanguage::En => format!("Bluetooth Battery · {count}"),
    }
}

#[derive(Debug, Default, Clone)]
struct DeviceAlertState {
    low_notified: bool,
    critical_notified: bool,
}

/// Stateful provider tracking connected Bluetooth devices and emitting transient island
/// activities on newly connected devices and low/critical battery transitions.
pub struct BluetoothBatteryProvider {
    running: bool,
    seeded: bool,
    devices: Vec<BluetoothBatteryDevice>,
    alerts: HashMap<String, DeviceAlertState>,
    active: Option<IslandActivity>,
}

impl Default for BluetoothBatteryProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl BluetoothBatteryProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            seeded: false,
            devices: Vec::new(),
            alerts: HashMap::new(),
            active: None,
        }
    }

    pub fn devices(&self) -> &[BluetoothBatteryDevice] {
        &self.devices
    }

    /// Clears all cached in-memory Bluetooth state (e.g. when the feature is disabled).
    pub fn clear(&mut self) {
        self.seeded = false;
        self.devices.clear();
        self.alerts.clear();
        self.active = None;
    }

    /// Feeds a freshly polled list of connected Bluetooth devices.
    ///
    /// Returns `(list_changed, Option<(BluetoothBatteryEvent, IslandActivity)>)`.
    /// The very first sample seeds state silently so startup never triggers spurious toasts.
    pub fn update_sample(
        &mut self,
        next_devices: Vec<BluetoothBatteryDevice>,
        lang: UiLanguage,
    ) -> (bool, Option<(BluetoothBatteryEvent, IslandActivity)>) {
        let list_changed = self.devices != next_devices;

        if !self.seeded {
            self.seeded = true;
            for dev in &next_devices {
                let mut st = DeviceAlertState::default();
                if dev.is_critical() {
                    st.critical_notified = true;
                    st.low_notified = true;
                } else if dev.is_low() {
                    st.low_notified = true;
                }
                self.alerts.insert(dev.dedup_key.clone(), st);
            }
            self.devices = next_devices;
            return (list_changed, None);
        }

        let prev_keys: HashSet<String> = self.devices.iter().map(|d| d.dedup_key.clone()).collect();
        let next_keys: HashSet<&str> = next_devices.iter().map(|d| d.dedup_key.as_str()).collect();
        self.alerts.retain(|k, _| next_keys.contains(k.as_str()));

        let mut chosen_event: Option<BluetoothBatteryEvent> = None;

        // Prioritize critical > low > connected so urgent warnings are never shadowed.
        for dev in &next_devices {
            let alert = self.alerts.entry(dev.dedup_key.clone()).or_default();
            if dev.battery_percent > BT_ALERT_RESET_PERCENT {
                alert.low_notified = false;
                alert.critical_notified = false;
            }

            let is_new = !prev_keys.contains(&dev.dedup_key);
            if dev.is_critical() && !alert.critical_notified {
                alert.critical_notified = true;
                alert.low_notified = true;
                chosen_event = Some(BluetoothBatteryEvent::CriticalBattery {
                    name: dev.name.clone(),
                    kind: dev.kind,
                    percent: dev.battery_percent,
                });
                break;
            } else if dev.is_low() && !alert.low_notified {
                alert.low_notified = true;
                if chosen_event.is_none() {
                    chosen_event = Some(BluetoothBatteryEvent::LowBattery {
                        name: dev.name.clone(),
                        kind: dev.kind,
                        percent: dev.battery_percent,
                    });
                }
            } else if is_new && chosen_event.is_none() {
                chosen_event = Some(BluetoothBatteryEvent::Connected {
                    name: dev.name.clone(),
                    kind: dev.kind,
                    percent: dev.battery_percent,
                });
            }
        }

        self.devices = next_devices;

        let act = chosen_event
            .as_ref()
            .map(|ev| build_bluetooth_activity(ev, lang));
        if let Some(a) = &act {
            self.active = Some(a.clone());
        }
        (list_changed, chosen_event.zip(act))
    }
}

fn build_bluetooth_activity(ev: &BluetoothBatteryEvent, lang: UiLanguage) -> IslandActivity {
    let (id, kind, percent, title, subtitle, priority, dur_ms) = match ev {
        BluetoothBatteryEvent::Connected {
            name,
            kind,
            percent,
        } => {
            let short = truncate_device_name(name, 18);
            (
                "bt_battery:connected",
                *kind,
                *percent,
                match lang {
                    UiLanguage::Zh => format!("{short} · {percent}%"),
                    UiLanguage::En => format!("{short} · {percent}%"),
                },
                Some(match lang {
                    UiLanguage::Zh => "蓝牙已连接".to_string(),
                    UiLanguage::En => "Bluetooth connected".to_string(),
                }),
                ActivityPriority::Normal,
                3_000,
            )
        }
        BluetoothBatteryEvent::LowBattery {
            name,
            kind,
            percent,
        } => {
            let short = truncate_device_name(name, 16);
            (
                "bt_battery:low",
                *kind,
                *percent,
                match lang {
                    UiLanguage::Zh => format!("{short} 电量偏低 {percent}%"),
                    UiLanguage::En => format!("{short} Low {percent}%"),
                },
                Some(match lang {
                    UiLanguage::Zh => "请及时充电".to_string(),
                    UiLanguage::En => "Charge soon".to_string(),
                }),
                ActivityPriority::High,
                4_500,
            )
        }
        BluetoothBatteryEvent::CriticalBattery {
            name,
            kind,
            percent,
        } => {
            let short = truncate_device_name(name, 14);
            (
                "bt_battery:critical",
                *kind,
                *percent,
                match lang {
                    UiLanguage::Zh => format!("{short} 电量严重不足 {percent}%"),
                    UiLanguage::En => format!("{short} Critical {percent}%"),
                },
                Some(match lang {
                    UiLanguage::Zh => "请立即充电".to_string(),
                    UiLanguage::En => "Charge immediately".to_string(),
                }),
                ActivityPriority::Critical,
                5_500,
            )
        }
    };

    let mut act = IslandActivity::new(id, "bluetooth_battery", title);
    act.priority = priority;
    act.glyph = kind.glyph().to_string();
    act.subtitle = subtitle;
    act.progress = Some(f64::from(percent.min(100)) / 100.0);
    act.wants_main_slot = true;
    act.auto_dismiss_after_ms = Some(dur_ms);
    act
}

impl IslandProvider for BluetoothBatteryProvider {
    fn id(&self) -> &'static str {
        "bluetooth_battery"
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
    use windows::Win32::Devices::DeviceAndDriverInstallation::{
        DIGCF_ALLCLASSES, DIGCF_PRESENT, HDEVINFO, SP_DEVINFO_DATA, SetupDiDestroyDeviceInfoList,
        SetupDiEnumDeviceInfo, SetupDiGetClassDevsW, SetupDiGetDevicePropertyW,
    };
    use windows::Win32::Devices::Properties::{
        DEVPKEY_Device_Class, DEVPKEY_Device_ContainerId, DEVPKEY_Device_DevNodeStatus,
        DEVPKEY_Device_DeviceDesc, DEVPKEY_Device_FriendlyName, DEVPKEY_Device_InstanceId,
        DEVPROP_TYPE_BOOLEAN, DEVPROP_TYPE_BYTE, DEVPROP_TYPE_GUID, DEVPROP_TYPE_STRING,
        DEVPROP_TYPE_UINT32, DEVPROPTYPE,
    };
    use windows::Win32::Foundation::DEVPROPKEY;
    use windows::core::{GUID, PCWSTR, w};

    use super::{BluetoothBatteryDevice, RawBluetoothNode, normalize_bluetooth_devices};

    /// `{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2` — standard Windows Bluetooth battery level (`0..=100`).
    const DEVPKEY_BLUETOOTH_BATTERY: DEVPROPKEY = DEVPROPKEY {
        fmtid: GUID::from_u128(0x104EA319_6EE2_4701_BD47_8DDBF425BBE5),
        pid: 2,
    };

    /// `{83DA6326-97A6-4088-9453-A1923F573B29} 15` — PnP `DEVPKEY_Device_IsConnected`.
    const DEVPKEY_DEVICE_IS_CONNECTED: DEVPROPKEY = DEVPROPKEY {
        fmtid: GUID::from_u128(0x83DA6326_97A6_4088_9453_A1923F573B29),
        pid: 15,
    };

    /// `{A92F26CA-EDA7-4B1D-9DB2-27B68AA5A2EB} 10` — `DEVPKEY_Bluetooth_ClassOfDevice`.
    const DEVPKEY_BLUETOOTH_CLASS_OF_DEVICE: DEVPROPKEY = DEVPROPKEY {
        fmtid: GUID::from_u128(0xA92F26CA_EDA7_4B1D_9DB2_27B68AA5A2EB),
        pid: 10,
    };

    /// `DN_STARTED` flag from `cfgmgr32.h`.
    const DN_STARTED: u32 = 0x0000_0008;

    /// RAII wrapper ensuring `SetupDiDestroyDeviceInfoList` is always called.
    struct DevInfoGuard(HDEVINFO);

    impl Drop for DevInfoGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = SetupDiDestroyDeviceInfoList(self.0);
                }
            }
        }
    }

    fn read_devprop_bytes(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<(DEVPROPTYPE, Vec<u8>)> {
        let mut prop_type = DEVPROPTYPE(0);
        let mut required_size = 0u32;
        let _ = unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                None,
                Some(&mut required_size),
                0,
            )
        };
        if required_size == 0 || required_size > 4096 {
            return None;
        }
        let mut buf = vec![0u8; required_size as usize];
        let ok = unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                Some(buf.as_mut_slice()),
                Some(&mut required_size),
                0,
            )
        }
        .is_ok();
        if !ok {
            return None;
        }
        buf.truncate(required_size as usize);
        Some((prop_type, buf))
    }

    fn read_devprop_string(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<String> {
        let (prop_type, buf) = read_devprop_bytes(dev_info, dev_data, key)?;
        if prop_type != DEVPROP_TYPE_STRING || buf.len() < 2 {
            return None;
        }
        let utf16: Vec<u16> = buf
            .as_chunks::<2>()
            .0
            .iter()
            .map(|&c| u16::from_le_bytes(c))
            .take_while(|&ch| ch != 0)
            .collect();
        if utf16.is_empty() {
            return None;
        }
        Some(String::from_utf16_lossy(&utf16))
    }

    fn read_devprop_guid(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<String> {
        let (prop_type, buf) = read_devprop_bytes(dev_info, dev_data, key)?;
        if prop_type != DEVPROP_TYPE_GUID || buf.len() < 16 {
            return None;
        }
        let d1 = u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]);
        let d2 = u16::from_le_bytes([buf[4], buf[5]]);
        let d3 = u16::from_le_bytes([buf[6], buf[7]]);
        Some(format!(
            "{d1:08x}-{d2:04x}-{d3:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
            buf[8], buf[9], buf[10], buf[11], buf[12], buf[13], buf[14], buf[15]
        ))
    }

    fn read_devprop_bool(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<bool> {
        let (prop_type, buf) = read_devprop_bytes(dev_info, dev_data, key)?;
        if prop_type != DEVPROP_TYPE_BOOLEAN || buf.is_empty() {
            return None;
        }
        Some(buf[0] != 0)
    }

    fn read_devprop_u32(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<u32> {
        let (prop_type, buf) = read_devprop_bytes(dev_info, dev_data, key)?;
        if prop_type != DEVPROP_TYPE_UINT32 || buf.len() < 4 {
            return None;
        }
        Some(u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]))
    }

    fn read_devprop_battery(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<u8> {
        let (prop_type, buf) = read_devprop_bytes(dev_info, dev_data, key)?;
        if prop_type == DEVPROP_TYPE_BYTE && !buf.is_empty() {
            return Some(buf[0]);
        }
        if prop_type == DEVPROP_TYPE_UINT32 && buf.len() >= 4 {
            let v = u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]);
            return u8::try_from(v).ok();
        }
        None
    }

    fn collect_enumerator_nodes(enumerator: PCWSTR, out: &mut Vec<RawBluetoothNode>) {
        let Ok(handle) = (unsafe {
            SetupDiGetClassDevsW(None, enumerator, None, DIGCF_ALLCLASSES | DIGCF_PRESENT)
        }) else {
            return;
        };
        if handle.is_invalid() {
            return;
        }
        let guard = DevInfoGuard(handle);

        let mut index = 0u32;
        loop {
            let mut dev_data = SP_DEVINFO_DATA {
                cbSize: std::mem::size_of::<SP_DEVINFO_DATA>() as u32,
                ..Default::default()
            };
            if unsafe { SetupDiEnumDeviceInfo(guard.0, index, &mut dev_data) }.is_err() {
                break;
            }
            index = index.saturating_add(1);

            let instance_id = read_devprop_string(guard.0, &dev_data, &DEVPKEY_Device_InstanceId)
                .unwrap_or_default();
            let container_id = read_devprop_guid(guard.0, &dev_data, &DEVPKEY_Device_ContainerId);
            let friendly_name =
                read_devprop_string(guard.0, &dev_data, &DEVPKEY_Device_FriendlyName);
            let device_desc = read_devprop_string(guard.0, &dev_data, &DEVPKEY_Device_DeviceDesc);
            let device_class = read_devprop_string(guard.0, &dev_data, &DEVPKEY_Device_Class);
            let class_of_device =
                read_devprop_u32(guard.0, &dev_data, &DEVPKEY_BLUETOOTH_CLASS_OF_DEVICE);
            let is_connected = read_devprop_bool(guard.0, &dev_data, &DEVPKEY_DEVICE_IS_CONNECTED);
            let is_started = read_devprop_u32(guard.0, &dev_data, &DEVPKEY_Device_DevNodeStatus)
                .is_some_and(|status| (status & DN_STARTED) != 0);
            let battery_percent =
                read_devprop_battery(guard.0, &dev_data, &DEVPKEY_BLUETOOTH_BATTERY);

            out.push(RawBluetoothNode {
                container_id,
                instance_id,
                friendly_name,
                device_desc,
                device_class,
                class_of_device,
                is_connected,
                is_present: true,
                is_started,
                battery_percent,
            });
        }
    }

    /// Queries currently connected Bluetooth devices with valid battery percentages using
    /// Windows native PnP `SetupAPI`. Returns an empty list gracefully if no Bluetooth
    /// adapter is present or if any PnP API call fails.
    pub fn sample_bluetooth_batteries() -> Vec<BluetoothBatteryDevice> {
        let mut nodes = Vec::new();
        for enumerator in [
            w!("BTHENUM"),
            w!("BTHLE"),
            w!("BTHLEDEVICE"),
            w!("BTHHFENUM"),
        ] {
            collect_enumerator_nodes(enumerator, &mut nodes);
        }
        normalize_bluetooth_devices(&nodes)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn node(instance_id: &str) -> RawBluetoothNode {
        RawBluetoothNode {
            container_id: None,
            instance_id: instance_id.to_string(),
            friendly_name: None,
            device_desc: None,
            device_class: None,
            class_of_device: None,
            is_connected: Some(true),
            is_present: true,
            is_started: true,
            battery_percent: None,
        }
    }

    #[test]
    fn extracts_bt_address_from_classic_and_ble_instance_ids() {
        assert_eq!(
            extract_bt_address_from_instance_id(r"BTHENUM\DEV_AABBCCDDEEFF\8&1234&0&0000"),
            Some("AABBCCDDEEFF".to_string())
        );
        assert_eq!(
            extract_bt_address_from_instance_id(
                r"BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}\7&1234&0&112233445566_C00000000"
            ),
            Some("112233445566".to_string())
        );
        assert_eq!(
            extract_bt_address_from_instance_id(r"BTHLE\DEV_000000000000\8&1"),
            None
        );
        assert_eq!(extract_bt_address_from_instance_id(r"USB\VID_1234"), None);
    }

    #[test]
    fn cleans_noisy_profile_suffixes_and_detects_generic_names() {
        assert_eq!(
            clean_bluetooth_device_name("Sony WH-1000XM5 Hands-Free AG Audio"),
            "Sony WH-1000XM5"
        );
        assert_eq!(clean_bluetooth_device_name("Bose QC45 Stereo"), "Bose QC45");
        assert_eq!(clean_bluetooth_device_name("   "), "");
        assert!(is_generic_pnp_node_name(
            "Bluetooth Low Energy GATT compliant HID device"
        ));
        assert!(is_generic_pnp_node_name(
            "Microsoft Bluetooth Avrcp Transport Driver"
        ));
        assert!(is_generic_pnp_node_name(""));
        assert!(!is_generic_pnp_node_name("MX Master 3S"));
    }

    #[test]
    fn classifies_device_kinds_by_cod_name_and_device_class() {
        // Major 0x04 Audio/Video
        assert_eq!(
            classify_device_kind(Some(0x240404), None, "Unknown"),
            BluetoothDeviceKind::Headphones
        );
        // Major 0x05 Peripheral, Minor 0x20 Pointing (Mouse)
        assert_eq!(
            classify_device_kind(Some(0x000580), None, "Unknown"),
            BluetoothDeviceKind::Mouse
        );
        // Major 0x05 Peripheral, Minor 0x10 Keyboard
        assert_eq!(
            classify_device_kind(Some(0x000540), None, "Unknown"),
            BluetoothDeviceKind::Keyboard
        );
        // Major 0x05 Peripheral, Minor 0x02 Gamepad
        assert_eq!(
            classify_device_kind(Some(0x000508), None, "Unknown"),
            BluetoothDeviceKind::Gamepad
        );
        // Name-based BLE classification
        assert_eq!(
            classify_device_kind(None, None, "Logitech MX Master 3S"),
            BluetoothDeviceKind::Mouse
        );
        assert_eq!(
            classify_device_kind(None, None, "Keychron K3 Pro"),
            BluetoothDeviceKind::Keyboard
        );
        assert_eq!(
            classify_device_kind(None, None, "Xbox Wireless Controller"),
            BluetoothDeviceKind::Gamepad
        );
        assert_eq!(
            classify_device_kind(None, None, "我的蓝牙耳机"),
            BluetoothDeviceKind::Headphones
        );
        // Device class fallback
        assert_eq!(
            classify_device_kind(None, Some("Mouse"), "Custom Pointer"),
            BluetoothDeviceKind::Mouse
        );
        assert_eq!(
            classify_device_kind(None, Some("Keyboard"), "Custom Deck"),
            BluetoothDeviceKind::Keyboard
        );
        assert_eq!(
            classify_device_kind(None, Some("AudioEndpoint"), "Custom Speaker"),
            BluetoothDeviceKind::Headphones
        );
        assert_eq!(
            classify_device_kind(None, Some("XboxComposite"), "Custom Pad"),
            BluetoothDeviceKind::Gamepad
        );
        assert_eq!(
            classify_device_kind(None, Some("Bluetooth"), "Mystery Gadget"),
            BluetoothDeviceKind::Generic
        );
    }

    #[test]
    fn deduplicates_multi_node_devices_filters_disconnected_and_invalid_and_sorts_stably() {
        let cid_hp = Some("11111111-2222-3333-4444-555555555555".to_string());
        let cid_mouse = Some("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee".to_string());
        let cid_offline = Some("99999999-8888-7777-6666-555555555555".to_string());

        let nodes = vec![
            // Headphones root node: clean name + CoD + connected, no battery directly on root
            RawBluetoothNode {
                container_id: cid_hp.clone(),
                friendly_name: Some("Sony WH-1000XM5".into()),
                class_of_device: Some(0x240404),
                is_connected: Some(true),
                battery_percent: None,
                ..node(r"BTHENUM\DEV_AABBCCDDEEFF\8&1")
            },
            // Headphones HFP node: noisy suffix + battery 80%
            RawBluetoothNode {
                container_id: cid_hp,
                friendly_name: Some("Sony WH-1000XM5 Hands-Free AG Audio".into()),
                is_connected: None,
                battery_percent: Some(80),
                ..node(r"BTHHFENUM\BTHHFPAUDIO\9&2")
            },
            // Mouse BLE GATT node: generic name on battery service + real name on dev node, 15%
            RawBluetoothNode {
                container_id: cid_mouse.clone(),
                friendly_name: Some("MX Master 3S".into()),
                device_class: Some("Mouse".into()),
                is_connected: Some(true),
                battery_percent: None,
                ..node(r"BTHLE\DEV_112233445566\8&1")
            },
            RawBluetoothNode {
                container_id: cid_mouse,
                friendly_name: Some("Bluetooth Low Energy GATT compliant HID device".into()),
                is_connected: None,
                battery_percent: Some(15),
                ..node(r"BTHLEDEVICE\{0000180F}\9&3")
            },
            // Disconnected keyboard with cached battery 60% -> MUST be excluded
            RawBluetoothNode {
                container_id: cid_offline,
                friendly_name: Some("Keychron Q1".into()),
                is_connected: Some(false),
                battery_percent: Some(60),
                ..node(r"BTHLE\DEV_FFEEDDCCBBAA\8&1")
            },
            // Invalid battery > 100 -> MUST be excluded
            RawBluetoothNode {
                container_id: Some("22222222-3333-4444-5555-666666666666".into()),
                friendly_name: Some("Broken Sensor".into()),
                is_connected: Some(true),
                battery_percent: Some(255),
                ..node(r"BTHLE\DEV_ABCDEF012345\8&1")
            },
            // Connected device without container ID, grouped by BT address, 0% is valid
            RawBluetoothNode {
                container_id: Some(ZERO_GUID.into()),
                friendly_name: Some("Xbox Wireless Controller".into()),
                is_connected: None,
                is_present: true,
                is_started: true,
                battery_percent: Some(0),
                ..node(r"BTHLE\DEV_1234567890AB\8&1")
            },
        ];

        let devices = normalize_bluetooth_devices(&nodes);
        assert_eq!(devices.len(), 3);

        // Sorted by lowest battery first: 0% Xbox -> 15% MX Master 3S -> 80% Sony WH-1000XM5
        assert_eq!(devices[0].name, "Xbox Wireless Controller");
        assert_eq!(devices[0].kind, BluetoothDeviceKind::Gamepad);
        assert_eq!(devices[0].battery_percent, 0);
        assert!(devices[0].is_critical());
        assert!(devices[0].is_low());

        assert_eq!(devices[1].name, "MX Master 3S");
        assert_eq!(devices[1].kind, BluetoothDeviceKind::Mouse);
        assert_eq!(devices[1].battery_percent, 15);
        assert!(devices[1].is_low());
        assert!(!devices[1].is_critical());

        assert_eq!(devices[2].name, "Sony WH-1000XM5");
        assert_eq!(devices[2].kind, BluetoothDeviceKind::Headphones);
        assert_eq!(devices[2].battery_percent, 80);
        assert!(!devices[2].is_low());
    }

    #[test]
    fn truncates_long_unicode_names_and_formats_bilingual_labels() {
        assert_eq!(truncate_device_name("Short", 10), "Short");
        assert_eq!(
            truncate_device_name("Sony WH-1000XM5 Wireless Headphones", 12),
            "Sony WH-100…"
        );
        assert_eq!(
            truncate_device_name("索尼降噪蓝牙耳机Pro", 6),
            "索尼降噪蓝…"
        );
        assert_eq!(truncate_device_name("abc", 1), "…");
        assert_eq!(truncate_device_name("abc", 0), "");

        assert_eq!(
            format_bluetooth_section_title(2, UiLanguage::Zh),
            "蓝牙设备电量 · 2"
        );
        assert_eq!(
            format_bluetooth_section_title(2, UiLanguage::En),
            "Bluetooth Battery · 2"
        );
        for kind in [
            BluetoothDeviceKind::Headphones,
            BluetoothDeviceKind::Mouse,
            BluetoothDeviceKind::Keyboard,
            BluetoothDeviceKind::Gamepad,
            BluetoothDeviceKind::Generic,
        ] {
            assert!(!kind.glyph().is_empty());
            assert!(!kind.label(UiLanguage::Zh).is_empty());
            assert!(!kind.label(UiLanguage::En).is_empty());
        }
    }

    #[test]
    fn provider_seeds_silently_then_emits_connect_low_and_critical_events_with_hysteresis() {
        let mut prov = BluetoothBatteryProvider::new();
        prov.start();
        assert_eq!(prov.id(), "bluetooth_battery");
        assert!(prov.peek().is_none());

        let mouse = BluetoothBatteryDevice {
            dedup_key: "cid:mouse".into(),
            name: "MX Master 3S".into(),
            kind: BluetoothDeviceKind::Mouse,
            battery_percent: 55,
        };
        // First sample seeds silently (no spurious startup toast)
        let (changed, ev) = prov.update_sample(vec![mouse.clone()], UiLanguage::Zh);
        assert!(changed);
        assert!(ev.is_none());
        assert_eq!(prov.devices().len(), 1);

        // Identical sample -> not changed, no event
        let (changed2, ev2) = prov.update_sample(vec![mouse.clone()], UiLanguage::Zh);
        assert!(!changed2);
        assert!(ev2.is_none());

        // New device connects -> emits Connected
        let hp = BluetoothBatteryDevice {
            dedup_key: "cid:hp".into(),
            name: "Sony WH-1000XM5".into(),
            kind: BluetoothDeviceKind::Headphones,
            battery_percent: 85,
        };
        let (changed3, ev3) = prov.update_sample(vec![mouse.clone(), hp.clone()], UiLanguage::Zh);
        assert!(changed3);
        let (ev3, act3) = ev3.expect("should emit Connected");
        assert!(matches!(
            ev3,
            BluetoothBatteryEvent::Connected { percent: 85, .. }
        ));
        assert_eq!(act3.provider_id, "bluetooth_battery");
        assert_eq!(act3.glyph, BluetoothDeviceKind::Headphones.glyph());
        assert!(prov.peek().is_some());

        // Mouse drops to 18% -> emits LowBattery once
        let mouse_low = BluetoothBatteryDevice {
            battery_percent: 18,
            ..mouse.clone()
        };
        let (_, ev_low) = prov.update_sample(vec![mouse_low.clone(), hp.clone()], UiLanguage::En);
        let (ev_low, act_low) = ev_low.expect("should emit LowBattery");
        assert!(matches!(
            ev_low,
            BluetoothBatteryEvent::LowBattery { percent: 18, .. }
        ));
        assert!(act_low.title.contains("18%"));
        assert_eq!(act_low.priority, ActivityPriority::High);

        // Still 16% -> does not spam LowBattery
        let mouse_low2 = BluetoothBatteryDevice {
            battery_percent: 16,
            ..mouse.clone()
        };
        let (_, ev_none) = prov.update_sample(vec![mouse_low2, hp.clone()], UiLanguage::Zh);
        assert!(ev_none.is_none());

        // Drops to 8% -> emits CriticalBattery
        let mouse_crit = BluetoothBatteryDevice {
            battery_percent: 8,
            ..mouse.clone()
        };
        let (_, ev_crit) = prov.update_sample(vec![mouse_crit, hp.clone()], UiLanguage::Zh);
        let (ev_crit, act_crit) = ev_crit.expect("should emit CriticalBattery");
        assert!(matches!(
            ev_crit,
            BluetoothBatteryEvent::CriticalBattery { percent: 8, .. }
        ));
        assert_eq!(act_crit.priority, ActivityPriority::Critical);

        // Charged above 25% -> resets alert flags; dropping to 19% emits LowBattery again
        let mouse_charged = BluetoothBatteryDevice {
            battery_percent: 40,
            ..mouse.clone()
        };
        let _ = prov.update_sample(vec![mouse_charged, hp.clone()], UiLanguage::Zh);
        let mouse_low_again = BluetoothBatteryDevice {
            battery_percent: 19,
            ..mouse
        };
        let (_, ev_low_again) = prov.update_sample(vec![mouse_low_again, hp], UiLanguage::Zh);
        assert!(matches!(
            ev_low_again,
            Some((BluetoothBatteryEvent::LowBattery { percent: 19, .. }, _))
        ));

        // Stopping hides peek; clearing resets everything
        prov.stop();
        assert!(prov.peek().is_none());
        prov.clear();
        assert!(prov.devices().is_empty());
    }
}
