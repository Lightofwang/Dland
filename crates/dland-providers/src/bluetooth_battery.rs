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
use std::sync::Mutex;
use std::time::{Duration, Instant};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

/// Default trailing-edge debounce window for Bluetooth PnP interface notifications.
pub const DEFAULT_BT_DEBOUNCE_MS: u64 = 400;
/// Low-frequency fallback refresh interval while at least one Bluetooth device is connected
/// and the island is active (covers battery changes that do not emit PnP topology events).
pub const DEFAULT_BT_FALLBACK_INTERVAL_SECS: u64 = 50;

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

/// Lightweight scalar summary collected during Phase 1 of the two-phase SetupAPI scan.
///
/// Only fixed-length stack properties (`ContainerId`, `IsConnected`, `DevNodeStatus`, `Battery`)
/// are read in Phase 1; string properties and `ClassOfDevice` are deferred to Phase 2 for
/// qualifying containers only.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Phase1NodeSummary {
    /// Raw 16-byte `DEVPKEY_Device_ContainerId` when non-zero; `None` if absent or all-zero.
    pub container_id: Option<[u8; 16]>,
    /// `DEVPKEY_Device_IsConnected`.
    pub is_connected: Option<bool>,
    /// Whether the devnode was enumerated with `DIGCF_PRESENT`.
    pub is_present: bool,
    /// Whether `DN_STARTED` is set in `DEVPKEY_Device_DevNodeStatus`.
    pub is_started: bool,
    /// Raw `DEVPKEY_Bluetooth_Battery` reading (`0..=100` valid; `>100` invalid).
    pub battery_percent: Option<u8>,
}

/// Phase 1.5 filter: given lightweight Phase 1 summaries across all Bluetooth enumerators,
/// returns the sorted indices of nodes that require Phase 2 string/metadata reads.
///
/// Guarantees 100% behavioral equivalence with [`normalize_bluetooth_devices`]:
/// - For nodes with a non-zero `container_id`, keeps **all** sibling nodes in containers that
///   are both connected and contain at least one valid (`0..=100`) battery reading.
/// - For fallback nodes without a `container_id`, keeps them only when at least one fallback
///   node reports a valid battery reading and at least one is potentially connected; otherwise
///   skips all fallback nodes.
pub fn select_phase2_indices(nodes: &[Phase1NodeSummary]) -> Vec<usize> {
    #[derive(Default, Clone, Copy)]
    struct ContainerAcc {
        has_explicit_connected: bool,
        has_explicit_disconnected: bool,
        has_active_present: bool,
        has_valid_battery: bool,
    }

    impl ContainerAcc {
        fn record(&mut self, n: &Phase1NodeSummary) {
            match n.is_connected {
                Some(true) => self.has_explicit_connected = true,
                Some(false) => self.has_explicit_disconnected = true,
                None => {}
            }
            if n.is_present && n.is_started {
                self.has_active_present = true;
            }
            if n.battery_percent.is_some_and(|p| p <= 100) {
                self.has_valid_battery = true;
            }
        }

        fn qualifies(self) -> bool {
            let connected = if self.has_explicit_connected {
                true
            } else if self.has_explicit_disconnected {
                false
            } else {
                self.has_active_present
            };
            connected && self.has_valid_battery
        }
    }

    let mut containers: HashMap<[u8; 16], ContainerAcc> = HashMap::new();
    let mut fallback_has_valid_battery = false;
    let mut fallback_has_potential_connected = false;

    for n in nodes {
        if let Some(cid) = n.container_id {
            containers.entry(cid).or_default().record(n);
        } else {
            if n.battery_percent.is_some_and(|p| p <= 100) {
                fallback_has_valid_battery = true;
            }
            if n.is_connected == Some(true)
                || (n.is_connected.is_none() && n.is_present && n.is_started)
            {
                fallback_has_potential_connected = true;
            }
        }
    }

    let keep_fallback = fallback_has_valid_battery && fallback_has_potential_connected;
    let mut selected = Vec::new();
    for (idx, n) in nodes.iter().enumerate() {
        let keep = match n.container_id {
            Some(cid) => containers.get(&cid).is_some_and(|acc| acc.qualifies()),
            None => keep_fallback,
        };
        if keep {
            selected.push(idx);
        }
    }
    selected
}

/// Formats a raw 16-byte Windows GUID (mixed-endian binary layout) into canonical lowercase
/// `xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx` form.
pub fn format_guid_bytes(buf: &[u8; 16]) -> String {
    let d1 = u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]);
    let d2 = u16::from_le_bytes([buf[4], buf[5]]);
    let d3 = u16::from_le_bytes([buf[6], buf[7]]);
    format!(
        "{d1:08x}-{d2:04x}-{d3:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        buf[8], buf[9], buf[10], buf[11], buf[12], buf[13], buf[14], buf[15]
    )
}

/// Known Bluetooth device interface class GUIDs (`u128` big-endian form matching `GUID::from_u128`).
const GUID_BTHPORT_INTERFACE_U128: u128 = 0x0850302A_B344_4FDA_9BE9_90576B8D46F0;
const GUID_BLUETOOTHLE_INTERFACE_U128: u128 = 0x781AEE18_7733_4CE4_ADD0_91F41C67B592;
const GUID_BLUETOOTH_GATT_BATTERY_U128: u128 = 0x0000180F_0000_1000_8000_00805F9B34FB;
const GUID_BLUETOOTH_HFP_AG_U128: u128 = 0x0000111E_0000_1000_8000_00805F9B34FB;

/// Returns `true` if a `CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE` event belongs to a Bluetooth
/// radio, Classic Bluetooth, HFP, or Bluetooth LE device interface.
///
/// Operates directly on the UTF-16 symbolic link slice with zero heap allocations so it is safe
/// and fast to call inside a Windows `CM_Register_Notification` callback.
pub fn is_bluetooth_pnp_interface(class_guid_u128: u128, symbolic_link_utf16: &[u16]) -> bool {
    if matches!(
        class_guid_u128,
        GUID_BTHPORT_INTERFACE_U128
            | GUID_BLUETOOTHLE_INTERFACE_U128
            | GUID_BLUETOOTH_GATT_BATTERY_U128
            | GUID_BLUETOOTH_HFP_AG_U128
    ) {
        return true;
    }
    contains_ascii_ci_utf16(symbolic_link_utf16, b"bth")
        || contains_ascii_ci_utf16(symbolic_link_utf16, b"-0000-1000-8000-00805f9b34fb")
}

fn contains_ascii_ci_utf16(haystack: &[u16], needle_lower: &[u8]) -> bool {
    if needle_lower.is_empty() || haystack.len() < needle_lower.len() {
        return false;
    }
    haystack.windows(needle_lower.len()).any(|win| {
        win.iter()
            .zip(needle_lower.iter())
            .all(|(&w, &n)| w <= 0x7F && (w as u8).to_ascii_lowercase() == n)
    })
}

#[derive(Default)]
struct BluetoothSlotState {
    latest: Option<Vec<BluetoothBatteryDevice>>,
    notified: bool,
}

/// Lock-guarded coalescing result slot delivering Bluetooth battery snapshots from
/// `dland-bt-watcher` to the UI thread with at-most-one pending `PostMessageW` notification.
pub struct BluetoothBatterySlot {
    state: Mutex<BluetoothSlotState>,
}

impl Default for BluetoothBatterySlot {
    fn default() -> Self {
        Self::new()
    }
}

impl BluetoothBatterySlot {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(BluetoothSlotState::default()),
        }
    }

    /// Stores the latest Bluetooth device list and returns `true` when the caller should post
    /// `WM_WORKER_BLUETOOTH` to the island window.
    pub fn publish(&self, devices: Vec<BluetoothBatteryDevice>) -> bool {
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        guard.latest = Some(devices);
        if !guard.notified {
            guard.notified = true;
            true
        } else {
            false
        }
    }

    /// Drains the latest pending device list and resets the notification coalescing flag.
    pub fn take(&self) -> Option<Vec<BluetoothBatteryDevice>> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        guard.notified = false;
        guard.latest.take()
    }

    /// Clears any unconsumed snapshot and resets the notification flag.
    pub fn clear(&self) {
        if let Ok(mut guard) = self.state.lock() {
            guard.latest = None;
            guard.notified = false;
        }
    }
}

/// Pure, deterministic scheduling state machine for `dland-bt-watcher`.
///
/// Enforces:
/// - Zero periodic polling (`None` = `INFINITE` wait) when no Bluetooth devices are connected
///   and PnP notifications are healthy, or while the island is hidden/yielding fullscreen.
/// - Trailing-edge debouncing (`debounce_window`) for bursts of Windows PnP arrival/removal events.
/// - Adaptive low-frequency fallback refresh (`fallback_interval`) only when `>= 1` connected
///   Bluetooth device exists and the island is visible.
/// - On-demand refresh when requested by the UI (Power panel expand, settings enable) or when
///   resuming from hidden if a PnP event occurred while suspended or connected data is stale.
#[derive(Debug, Clone)]
pub struct BluetoothWatchState {
    debounce_window: Duration,
    fallback_interval: Duration,
    suspended: bool,
    pnp_healthy: bool,
    has_connected_devices: bool,
    pending_debounce_deadline: Option<Instant>,
    pending_immediate_refresh: bool,
    dirty_while_suspended: bool,
    last_sample_at: Option<Instant>,
    last_emitted: Option<Vec<BluetoothBatteryDevice>>,
}

impl BluetoothWatchState {
    pub fn new(
        debounce_window: Duration,
        fallback_interval: Duration,
        initially_suspended: bool,
        pnp_healthy: bool,
    ) -> Self {
        Self {
            debounce_window,
            fallback_interval,
            suspended: initially_suspended,
            pnp_healthy,
            has_connected_devices: false,
            pending_debounce_deadline: None,
            pending_immediate_refresh: !initially_suspended,
            dirty_while_suspended: initially_suspended,
            last_sample_at: None,
            last_emitted: None,
        }
    }

    pub fn is_suspended(&self) -> bool {
        self.suspended
    }

    pub fn has_connected_devices(&self) -> bool {
        self.has_connected_devices
    }

    /// Records a Windows PnP Bluetooth interface arrival/removal notification.
    pub fn on_pnp_event(&mut self, now: Instant) {
        if self.suspended {
            self.dirty_while_suspended = true;
        } else {
            self.pending_debounce_deadline = Some(now + self.debounce_window);
        }
    }

    /// Requests an immediate on-demand refresh (e.g. Power panel expanded or feature enabled).
    pub fn on_refresh_requested(&mut self) {
        if self.suspended {
            self.dirty_while_suspended = true;
        } else {
            self.pending_immediate_refresh = true;
            self.pending_debounce_deadline = None;
        }
    }

    /// Updates visibility suspension state. Pausing suspends all periodic fallback refreshes;
    /// resuming triggers an immediate check only when a PnP event arrived while hidden,
    /// no baseline sample has run yet, or connected device readings are stale.
    pub fn set_suspended(&mut self, suspended: bool, now: Instant) {
        if self.suspended == suspended {
            return;
        }
        self.suspended = suspended;
        if suspended {
            if self.pending_immediate_refresh || self.pending_debounce_deadline.is_some() {
                self.dirty_while_suspended = true;
            }
            self.pending_immediate_refresh = false;
            self.pending_debounce_deadline = None;
        } else {
            let stale_connected = self.has_connected_devices
                && self
                    .last_sample_at
                    .is_none_or(|t| now.saturating_duration_since(t) >= self.fallback_interval);
            if self.dirty_while_suspended || self.last_sample_at.is_none() || stale_connected {
                self.pending_immediate_refresh = true;
                self.dirty_while_suspended = false;
            }
        }
    }

    /// Returns `true` when the watcher should perform a SetupAPI sample right now.
    pub fn should_sample(&self, now: Instant) -> bool {
        if self.suspended {
            return false;
        }
        if self.pending_immediate_refresh {
            return true;
        }
        if self.pending_debounce_deadline.is_some_and(|d| now >= d) {
            return true;
        }
        if (self.has_connected_devices || !self.pnp_healthy)
            && self
                .last_sample_at
                .is_none_or(|t| now.saturating_duration_since(t) >= self.fallback_interval)
        {
            return true;
        }
        false
    }

    /// Computes the next wait timeout for `WaitForMultipleObjects`, or `None` for `INFINITE`.
    pub fn next_wait_timeout(&self, now: Instant) -> Option<Duration> {
        if self.suspended {
            return None;
        }
        if self.pending_immediate_refresh {
            return Some(Duration::ZERO);
        }
        if let Some(deadline) = self.pending_debounce_deadline {
            return Some(deadline.saturating_duration_since(now));
        }
        if self.has_connected_devices || !self.pnp_healthy {
            let next_fallback = match self.last_sample_at {
                Some(t) => t + self.fallback_interval,
                None => now,
            };
            return Some(next_fallback.saturating_duration_since(now));
        }
        None
    }

    /// Records a completed sample and returns `Some(devices)` only if the snapshot changed
    /// (always returning `Some` on the very first sample so the provider seeds cleanly).
    pub fn record_sample(
        &mut self,
        devices: Vec<BluetoothBatteryDevice>,
        now: Instant,
    ) -> Option<Vec<BluetoothBatteryDevice>> {
        self.last_sample_at = Some(now);
        self.pending_immediate_refresh = false;
        self.pending_debounce_deadline = None;
        self.dirty_while_suspended = false;
        self.has_connected_devices = !devices.is_empty();

        if self.last_emitted.as_ref() != Some(&devices) {
            self.last_emitted = Some(devices.clone());
            Some(devices)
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

    use windows::Win32::Devices::DeviceAndDriverInstallation::{
        CM_NOTIFY_ACTION, CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL,
        CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL, CM_NOTIFY_EVENT_DATA, CM_NOTIFY_EVENT_DATA_0_0,
        CM_NOTIFY_FILTER, CM_NOTIFY_FILTER_FLAG_ALL_INTERFACE_CLASSES,
        CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE, CM_Register_Notification,
        CM_Unregister_Notification, CR_SUCCESS, DIGCF_ALLCLASSES, DIGCF_PRESENT, HCMNOTIFICATION,
        HDEVINFO, SP_DEVINFO_DATA, SetupDiDestroyDeviceInfoList, SetupDiEnumDeviceInfo,
        SetupDiGetClassDevsW, SetupDiGetDevicePropertyW,
    };
    use windows::Win32::Devices::Properties::{
        DEVPKEY_Device_Class, DEVPKEY_Device_ContainerId, DEVPKEY_Device_DevNodeStatus,
        DEVPKEY_Device_DeviceDesc, DEVPKEY_Device_FriendlyName, DEVPKEY_Device_InstanceId,
        DEVPROP_TYPE_BOOLEAN, DEVPROP_TYPE_BYTE, DEVPROP_TYPE_GUID, DEVPROP_TYPE_STRING,
        DEVPROP_TYPE_UINT32, DEVPROPTYPE,
    };
    use windows::Win32::Foundation::{
        CloseHandle, DEVPROPKEY, ERROR_INSUFFICIENT_BUFFER, HANDLE, WAIT_OBJECT_0,
    };
    use windows::Win32::System::Threading::{
        CreateEventW, INFINITE, SetEvent, WaitForMultipleObjects,
    };
    use windows::core::{GUID, w};

    use super::{
        BluetoothBatteryDevice, BluetoothWatchState, DEFAULT_BT_DEBOUNCE_MS,
        DEFAULT_BT_FALLBACK_INTERVAL_SECS, Phase1NodeSummary, RawBluetoothNode, format_guid_bytes,
        is_bluetooth_pnp_interface, normalize_bluetooth_devices, select_phase2_indices,
    };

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

    /// Upper bound on variable-length PnP string property reads (bytes).
    const MAX_DEVPROP_BYTES: usize = 4096;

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

    /// Reusable scratch buffers for variable-length PnP string property reads.
    struct PropScratch {
        raw: Vec<u8>,
        utf16: Vec<u16>,
    }

    impl PropScratch {
        fn new() -> Self {
            Self {
                raw: vec![0u8; 512],
                utf16: Vec::with_capacity(256),
            }
        }
    }

    /// Reads a fixed-length boolean property using a stack buffer (1 syscall, 0 heap allocations).
    fn read_devprop_bool_stack(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<bool> {
        let mut prop_type = DEVPROPTYPE(0);
        let mut required_size = 0u32;
        let mut buf = [0u8; 4];
        unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                Some(&mut buf),
                Some(&mut required_size),
                0,
            )
        }
        .ok()?;
        if prop_type != DEVPROP_TYPE_BOOLEAN || required_size == 0 {
            return None;
        }
        Some(buf[0] != 0)
    }

    /// Reads a fixed-length `u32` property using a stack buffer (1 syscall, 0 heap allocations).
    fn read_devprop_u32_stack(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<u32> {
        let mut prop_type = DEVPROPTYPE(0);
        let mut required_size = 0u32;
        let mut buf = [0u8; 4];
        unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                Some(&mut buf),
                Some(&mut required_size),
                0,
            )
        }
        .ok()?;
        if prop_type != DEVPROP_TYPE_UINT32 || required_size < 4 {
            return None;
        }
        Some(u32::from_le_bytes(buf))
    }

    /// Reads `DEVPKEY_BLUETOOTH_BATTERY` (`BYTE` or `UINT32`) using a 4-byte stack buffer
    /// (1 syscall, 0 heap allocations).
    fn read_devprop_battery_stack(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<u8> {
        let mut prop_type = DEVPROPTYPE(0);
        let mut required_size = 0u32;
        let mut buf = [0u8; 4];
        unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                Some(&mut buf),
                Some(&mut required_size),
                0,
            )
        }
        .ok()?;
        if prop_type == DEVPROP_TYPE_BYTE && required_size >= 1 {
            return Some(buf[0]);
        }
        if prop_type == DEVPROP_TYPE_UINT32 && required_size >= 4 {
            let v = u32::from_le_bytes(buf);
            return u8::try_from(v).ok();
        }
        None
    }

    /// Reads a non-zero 16-byte GUID property using a stack buffer (1 syscall, 0 heap allocations).
    fn read_devprop_guid_stack(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
    ) -> Option<[u8; 16]> {
        let mut prop_type = DEVPROPTYPE(0);
        let mut required_size = 0u32;
        let mut buf = [0u8; 16];
        unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                Some(&mut buf),
                Some(&mut required_size),
                0,
            )
        }
        .ok()?;
        if prop_type != DEVPROP_TYPE_GUID || required_size < 16 || buf == [0u8; 16] {
            return None;
        }
        Some(buf)
    }

    /// Reads a UTF-16 string property reusing `scratch.raw` and `scratch.utf16`, retrying only
    /// when `ERROR_INSUFFICIENT_BUFFER` is returned.
    fn read_devprop_string_reused(
        dev_info: HDEVINFO,
        dev_data: &SP_DEVINFO_DATA,
        key: &DEVPROPKEY,
        scratch: &mut PropScratch,
    ) -> Option<String> {
        let mut prop_type = DEVPROPTYPE(0);
        let mut required_size = 0u32;
        let first = unsafe {
            SetupDiGetDevicePropertyW(
                dev_info,
                dev_data,
                key,
                &mut prop_type,
                Some(scratch.raw.as_mut_slice()),
                Some(&mut required_size),
                0,
            )
        };
        if let Err(err) = first {
            if err.code() != ERROR_INSUFFICIENT_BUFFER.to_hresult() {
                return None;
            }
            let needed = required_size as usize;
            if !(2..=MAX_DEVPROP_BYTES).contains(&needed) {
                return None;
            }
            if scratch.raw.len() < needed {
                scratch.raw.resize(needed, 0);
            }
            unsafe {
                SetupDiGetDevicePropertyW(
                    dev_info,
                    dev_data,
                    key,
                    &mut prop_type,
                    Some(&mut scratch.raw[..needed]),
                    Some(&mut required_size),
                    0,
                )
            }
            .ok()?;
        }

        let len = (required_size as usize).min(scratch.raw.len());
        if prop_type != DEVPROP_TYPE_STRING || len < 2 {
            return None;
        }
        scratch.utf16.clear();
        for &chunk in scratch.raw[..len].as_chunks::<2>().0 {
            let ch = u16::from_le_bytes(chunk);
            if ch == 0 {
                break;
            }
            scratch.utf16.push(ch);
        }
        if scratch.utf16.is_empty() {
            return None;
        }
        Some(String::from_utf16_lossy(&scratch.utf16))
    }

    struct Phase1Entry {
        enum_idx: usize,
        dev_data: SP_DEVINFO_DATA,
        summary: Phase1NodeSummary,
    }

    /// Queries currently connected Bluetooth devices with valid battery percentages using
    /// Windows native PnP `SetupAPI` with two-phase early filtering and reusable scratch buffers.
    ///
    /// - **Phase 1**: Opens all 4 Bluetooth PnP enumerators (`BTHENUM`, `BTHLE`, `BTHLEDEVICE`,
    ///   `BTHHFENUM`) and reads only stack-allocated scalar properties (`ContainerId`,
    ///   `IsConnected`, `DevNodeStatus`, `Battery`) with zero heap allocations per node.
    /// - **Phase 2**: Reads `InstanceId`, `FriendlyName`, `DeviceDesc`, `DeviceClass`, and
    ///   `ClassOfDevice` (reusing a single `PropScratch`) exclusively for nodes belonging to
    ///   connected containers with valid battery readings (or qualifying fallback nodes).
    pub fn sample_bluetooth_batteries() -> Vec<BluetoothBatteryDevice> {
        let enumerators = [
            w!("BTHENUM"),
            w!("BTHLE"),
            w!("BTHLEDEVICE"),
            w!("BTHHFENUM"),
        ];

        let mut guards: Vec<DevInfoGuard> = Vec::with_capacity(enumerators.len());
        let mut entries: Vec<Phase1Entry> = Vec::new();
        let mut summaries: Vec<Phase1NodeSummary> = Vec::new();

        // Phase 1: Lightweight scalar-only enumeration across all 4 Bluetooth device trees.
        for enumerator in enumerators {
            let Ok(handle) = (unsafe {
                SetupDiGetClassDevsW(None, enumerator, None, DIGCF_ALLCLASSES | DIGCF_PRESENT)
            }) else {
                continue;
            };
            if handle.is_invalid() {
                continue;
            }
            let enum_idx = guards.len();
            guards.push(DevInfoGuard(handle));

            let mut index = 0u32;
            loop {
                let mut dev_data = SP_DEVINFO_DATA {
                    cbSize: std::mem::size_of::<SP_DEVINFO_DATA>() as u32,
                    ..Default::default()
                };
                if unsafe { SetupDiEnumDeviceInfo(handle, index, &mut dev_data) }.is_err() {
                    break;
                }
                index = index.saturating_add(1);

                let container_id =
                    read_devprop_guid_stack(handle, &dev_data, &DEVPKEY_Device_ContainerId);
                let is_connected =
                    read_devprop_bool_stack(handle, &dev_data, &DEVPKEY_DEVICE_IS_CONNECTED);
                let is_started =
                    read_devprop_u32_stack(handle, &dev_data, &DEVPKEY_Device_DevNodeStatus)
                        .is_some_and(|status| (status & DN_STARTED) != 0);
                let battery_percent =
                    read_devprop_battery_stack(handle, &dev_data, &DEVPKEY_BLUETOOTH_BATTERY);

                let summary = Phase1NodeSummary {
                    container_id,
                    is_connected,
                    is_present: true,
                    is_started,
                    battery_percent,
                };
                summaries.push(summary);
                entries.push(Phase1Entry {
                    enum_idx,
                    dev_data,
                    summary,
                });
            }
        }

        // Phase 1.5: Early filter — skip all string/CoD reads when no container qualifies.
        let selected = select_phase2_indices(&summaries);
        if selected.is_empty() {
            return Vec::new();
        }

        // Phase 2: Read string names and CoD only for nodes in qualifying containers.
        let mut scratch = PropScratch::new();
        let mut nodes = Vec::with_capacity(selected.len());
        for idx in selected {
            let entry = &entries[idx];
            let handle = guards[entry.enum_idx].0;
            let dev_data = &entry.dev_data;

            let instance_id = read_devprop_string_reused(
                handle,
                dev_data,
                &DEVPKEY_Device_InstanceId,
                &mut scratch,
            )
            .unwrap_or_default();
            let friendly_name = read_devprop_string_reused(
                handle,
                dev_data,
                &DEVPKEY_Device_FriendlyName,
                &mut scratch,
            );
            let device_desc = read_devprop_string_reused(
                handle,
                dev_data,
                &DEVPKEY_Device_DeviceDesc,
                &mut scratch,
            );
            let device_class =
                read_devprop_string_reused(handle, dev_data, &DEVPKEY_Device_Class, &mut scratch);
            let class_of_device =
                read_devprop_u32_stack(handle, dev_data, &DEVPKEY_BLUETOOTH_CLASS_OF_DEVICE);

            nodes.push(RawBluetoothNode {
                container_id: entry.summary.container_id.as_ref().map(format_guid_bytes),
                instance_id,
                friendly_name,
                device_desc,
                device_class,
                class_of_device,
                is_connected: entry.summary.is_connected,
                is_present: entry.summary.is_present,
                is_started: entry.summary.is_started,
                battery_percent: entry.summary.battery_percent,
            });
        }

        normalize_bluetooth_devices(&nodes)
    }

    struct EventHandleGuard(HANDLE);

    unsafe impl Send for EventHandleGuard {}
    unsafe impl Sync for EventHandleGuard {}

    impl EventHandleGuard {
        fn new(manual_reset: bool) -> Option<Self> {
            let h = unsafe { CreateEventW(None, manual_reset, false, None) }.ok()?;
            if h.is_invalid() { None } else { Some(Self(h)) }
        }

        fn raw(&self) -> HANDLE {
            self.0
        }

        fn signal(&self) {
            unsafe {
                let _ = SetEvent(self.0);
            }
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
        event: EventHandleGuard,
        signaled: AtomicBool,
    }

    impl StopEvent {
        fn new_manual_reset() -> Option<Self> {
            Some(Self {
                event: EventHandleGuard::new(true)?,
                signaled: AtomicBool::new(false),
            })
        }

        fn signal(&self) {
            self.signaled.store(true, Ordering::SeqCst);
            self.event.signal();
        }

        fn is_signaled(&self) -> bool {
            self.signaled.load(Ordering::SeqCst)
        }

        fn raw(&self) -> HANDLE {
            self.event.raw()
        }
    }

    #[derive(Default)]
    struct WatcherControl {
        refresh_requested: bool,
        suspended: bool,
    }

    struct PnpCallbackContext {
        pnp_event: EventHandleGuard,
        stop_event: Arc<StopEvent>,
    }

    /// RAII guard for `CM_Register_Notification`.
    ///
    /// Dropping this guard calls `CM_Unregister_Notification`, which synchronously waits for
    /// any in-flight callback invocations to finish before returning. It MUST be dropped before
    /// the [`PnpCallbackContext`] passed to `CM_Register_Notification`.
    struct CmNotificationGuard(HCMNOTIFICATION);

    impl Drop for CmNotificationGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = CM_Unregister_Notification(self.0);
                }
            }
        }
    }

    unsafe extern "system" fn bt_pnp_notify_callback(
        _hnotify: HCMNOTIFICATION,
        context: *const core::ffi::c_void,
        action: CM_NOTIFY_ACTION,
        event_data: *const CM_NOTIFY_EVENT_DATA,
        event_data_size: u32,
    ) -> u32 {
        if context.is_null() {
            return 0;
        }
        if action != CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL
            && action != CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL
        {
            return 0;
        }
        let ctx = unsafe { &*(context as *const PnpCallbackContext) };
        if ctx.stop_event.is_signaled() {
            return 0;
        }

        let mut is_bt = false;
        if !event_data.is_null() {
            let data = unsafe { &*event_data };
            if data.FilterType == CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE {
                let class_guid = unsafe { data.u.DeviceInterface.ClassGuid };
                let sym_offset = core::mem::offset_of!(CM_NOTIFY_EVENT_DATA, u)
                    + core::mem::offset_of!(CM_NOTIFY_EVENT_DATA_0_0, SymbolicLink);
                let sym_slice = if (event_data_size as usize) > sym_offset {
                    let max_u16s = ((event_data_size as usize) - sym_offset) / 2;
                    let sym_ptr = unsafe { data.u.DeviceInterface.SymbolicLink.as_ptr() };
                    let raw = unsafe { core::slice::from_raw_parts(sym_ptr, max_u16s) };
                    let nul_pos = raw.iter().position(|&c| c == 0).unwrap_or(raw.len());
                    &raw[..nul_pos]
                } else {
                    &[]
                };
                is_bt = is_bluetooth_pnp_interface(class_guid.to_u128(), sym_slice);
            }
        }

        if is_bt {
            ctx.pnp_event.signal();
        }
        0
    }

    fn register_bt_pnp_notification(ctx: &PnpCallbackContext) -> Option<CmNotificationGuard> {
        let filter = CM_NOTIFY_FILTER {
            cbSize: std::mem::size_of::<CM_NOTIFY_FILTER>() as u32,
            Flags: CM_NOTIFY_FILTER_FLAG_ALL_INTERFACE_CLASSES,
            FilterType: CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
            ..Default::default()
        };
        let mut handle = HCMNOTIFICATION::default();
        let cr = unsafe {
            CM_Register_Notification(
                &filter,
                Some((ctx as *const PnpCallbackContext).cast()),
                Some(bt_pnp_notify_callback),
                &mut handle,
            )
        };
        if cr == CR_SUCCESS && !handle.is_invalid() {
            Some(CmNotificationGuard(handle))
        } else {
            None
        }
    }

    /// Dedicated event-driven Windows Bluetooth battery watcher running on `"dland-bt-watcher"`.
    ///
    /// Subscribes to Windows PnP device interface arrival/removal via `CM_Register_Notification`
    /// with debounced SetupAPI sampling, adaptive low-frequency fallback refresh when connected
    /// devices are present, and zero periodic polling when idle or suspended.
    pub struct BluetoothBatteryWatcher {
        stop_event: Arc<StopEvent>,
        wake_event: Arc<EventHandleGuard>,
        control: Arc<Mutex<WatcherControl>>,
        join_handle: Option<JoinHandle<()>>,
    }

    impl BluetoothBatteryWatcher {
        /// Spawns `"dland-bt-watcher"` and invokes `on_snapshot` whenever the normalized
        /// connected Bluetooth device list changes (including initial baseline scan).
        pub fn spawn<F>(initially_suspended: bool, on_snapshot: F) -> Option<Self>
        where
            F: Fn(Vec<BluetoothBatteryDevice>) + Send + 'static,
        {
            let stop_event = Arc::new(StopEvent::new_manual_reset()?);
            let wake_event = Arc::new(EventHandleGuard::new(false)?);
            let control = Arc::new(Mutex::new(WatcherControl {
                refresh_requested: false,
                suspended: initially_suspended,
            }));

            let thread_stop = Arc::clone(&stop_event);
            let thread_wake = Arc::clone(&wake_event);
            let thread_control = Arc::clone(&control);

            let join_handle = std::thread::Builder::new()
                .name("dland-bt-watcher".into())
                .spawn(move || {
                    run_bt_watcher_loop(
                        initially_suspended,
                        thread_stop,
                        thread_wake,
                        thread_control,
                        on_snapshot,
                    );
                })
                .ok()?;

            Some(Self {
                stop_event,
                wake_event,
                control,
                join_handle: Some(join_handle),
            })
        }

        /// Signals the watcher thread to perform an on-demand Bluetooth battery refresh.
        pub fn request_refresh(&self) {
            if let Ok(mut ctrl) = self.control.lock() {
                ctrl.refresh_requested = true;
            }
            self.wake_event.signal();
        }

        /// Suspends or resumes periodic fallback refreshes based on island visibility.
        pub fn set_suspended(&self, suspended: bool) {
            let changed = if let Ok(mut ctrl) = self.control.lock() {
                if ctrl.suspended != suspended {
                    ctrl.suspended = suspended;
                    true
                } else {
                    false
                }
            } else {
                false
            };
            if changed {
                self.wake_event.signal();
            }
        }

        /// Signals the watcher thread to unregister `CM_Register_Notification` and exit cleanly
        /// (idempotent).
        pub fn shutdown(&mut self) {
            self.stop_event.signal();
            if let Some(handle) = self.join_handle.take() {
                let _ = handle.join();
            }
        }
    }

    impl Drop for BluetoothBatteryWatcher {
        fn drop(&mut self) {
            self.shutdown();
        }
    }

    fn run_bt_watcher_loop<F>(
        initially_suspended: bool,
        stop_event: Arc<StopEvent>,
        wake_event: Arc<EventHandleGuard>,
        control: Arc<Mutex<WatcherControl>>,
        on_snapshot: F,
    ) where
        F: Fn(Vec<BluetoothBatteryDevice>) + Send + 'static,
    {
        let Some(pnp_event) = EventHandleGuard::new(false) else {
            return;
        };

        // Allocate callback context on the heap so its address stays pinned for the entire
        // lifetime of `cm_guard`. `cm_guard` is explicitly dropped BEFORE `pnp_ctx`.
        let pnp_ctx = Box::new(PnpCallbackContext {
            pnp_event,
            stop_event: Arc::clone(&stop_event),
        });
        let cm_guard = register_bt_pnp_notification(&pnp_ctx);
        let pnp_healthy = cm_guard.is_some();

        let mut state = BluetoothWatchState::new(
            Duration::from_millis(DEFAULT_BT_DEBOUNCE_MS),
            Duration::from_secs(DEFAULT_BT_FALLBACK_INTERVAL_SECS),
            initially_suspended,
            pnp_healthy,
        );

        let wait_handles = [stop_event.raw(), wake_event.raw(), pnp_ctx.pnp_event.raw()];

        while !stop_event.is_signaled() {
            // Drain any pending control updates from the UI thread.
            let now = Instant::now();
            if let Ok(mut ctrl) = control.lock() {
                let suspended = ctrl.suspended;
                let refresh = std::mem::take(&mut ctrl.refresh_requested);
                drop(ctrl);
                state.set_suspended(suspended, now);
                if refresh {
                    state.on_refresh_requested();
                }
            }

            if state.should_sample(now) {
                let devices = sample_bluetooth_batteries();
                let sampled_at = Instant::now();
                if let Some(changed) = state.record_sample(devices, sampled_at)
                    && !stop_event.is_signaled()
                {
                    on_snapshot(changed);
                }
                continue;
            }

            let timeout_ms = match state.next_wait_timeout(Instant::now()) {
                Some(dur) => dur.as_millis().min(u128::from(u32::MAX - 1)) as u32,
                None => INFINITE,
            };

            let wait_res = unsafe { WaitForMultipleObjects(&wait_handles, false, timeout_ms) };
            if wait_res == WAIT_OBJECT_0 || stop_event.is_signaled() {
                break;
            }
            if wait_res.0 == WAIT_OBJECT_0.0 + 2 {
                state.on_pnp_event(Instant::now());
            }
            // WAIT_OBJECT_0 + 1 (wake_event) or WAIT_TIMEOUT simply loops to re-evaluate state.
        }

        // Unregister PnP notification first (synchronously drains any in-flight callbacks)
        // before freeing `pnp_ctx` and its event handle.
        drop(cm_guard);
        drop(pnp_ctx);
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

    #[test]
    fn two_phase_filter_preserves_exact_equivalence_and_skips_inactive_containers() {
        let cid_hp_bytes = [
            0x11, 0x11, 0x11, 0x11, 0x22, 0x22, 0x33, 0x33, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55,
            0x55, 0x55,
        ];
        let cid_hp = Some(format_guid_bytes(&cid_hp_bytes));
        let cid_offline_bytes = [0x99u8; 16];
        let cid_offline = Some(format_guid_bytes(&cid_offline_bytes));
        let cid_no_bat_bytes = [0x77u8; 16];
        let cid_no_bat = Some(format_guid_bytes(&cid_no_bat_bytes));
        let cid_bad_bat_bytes = [0x88u8; 16];
        let cid_bad_bat = Some(format_guid_bytes(&cid_bad_bat_bytes));

        let full_nodes = vec![
            // Qualifying headphones root node (no battery, has name + CoD)
            RawBluetoothNode {
                container_id: cid_hp.clone(),
                friendly_name: Some("Sony WH-1000XM5".into()),
                class_of_device: Some(0x240404),
                is_connected: Some(true),
                battery_percent: None,
                ..node(r"BTHENUM\DEV_AABBCCDDEEFF\8&1")
            },
            // Qualifying headphones HFP sibling node (has battery, noisy name)
            RawBluetoothNode {
                container_id: cid_hp,
                friendly_name: Some("Sony WH-1000XM5 Hands-Free AG Audio".into()),
                is_connected: None,
                battery_percent: Some(72),
                ..node(r"BTHHFENUM\BTHHFPAUDIO\9&2")
            },
            // Disconnected device with cached battery -> skipped in Phase 1.5
            RawBluetoothNode {
                container_id: cid_offline,
                friendly_name: Some("Keychron Q1".into()),
                is_connected: Some(false),
                battery_percent: Some(60),
                ..node(r"BTHLE\DEV_FFEEDDCCBBAA\8&1")
            },
            // Connected device with no battery property -> skipped in Phase 1.5
            RawBluetoothNode {
                container_id: cid_no_bat,
                friendly_name: Some("Bluetooth Speaker".into()),
                is_connected: Some(true),
                battery_percent: None,
                ..node(r"BTHENUM\DEV_111122223333\8&1")
            },
            // Connected device with invalid battery > 100 -> skipped in Phase 1.5
            RawBluetoothNode {
                container_id: cid_bad_bat,
                friendly_name: Some("Broken Sensor".into()),
                is_connected: Some(true),
                battery_percent: Some(255),
                ..node(r"BTHLE\DEV_ABCDEF012345\8&1")
            },
            // Fallback node without container_id and without battery -> skipped when no fallback battery exists
            RawBluetoothNode {
                container_id: None,
                friendly_name: Some("Fallback No Battery".into()),
                is_connected: Some(true),
                battery_percent: None,
                ..node(r"BTHLE\DEV_555566667777\8&1")
            },
        ];

        let summaries: Vec<Phase1NodeSummary> = vec![
            Phase1NodeSummary {
                container_id: Some(cid_hp_bytes),
                is_connected: Some(true),
                is_present: true,
                is_started: true,
                battery_percent: None,
            },
            Phase1NodeSummary {
                container_id: Some(cid_hp_bytes),
                is_connected: None,
                is_present: true,
                is_started: true,
                battery_percent: Some(72),
            },
            Phase1NodeSummary {
                container_id: Some(cid_offline_bytes),
                is_connected: Some(false),
                is_present: true,
                is_started: true,
                battery_percent: Some(60),
            },
            Phase1NodeSummary {
                container_id: Some(cid_no_bat_bytes),
                is_connected: Some(true),
                is_present: true,
                is_started: true,
                battery_percent: None,
            },
            Phase1NodeSummary {
                container_id: Some(cid_bad_bat_bytes),
                is_connected: Some(true),
                is_present: true,
                is_started: true,
                battery_percent: Some(255),
            },
            Phase1NodeSummary {
                container_id: None,
                is_connected: Some(true),
                is_present: true,
                is_started: true,
                battery_percent: None,
            },
        ];

        let selected = select_phase2_indices(&summaries);
        // Only the two sibling nodes of the qualifying headphones container survive Phase 1.5!
        assert_eq!(selected, vec![0, 1]);

        let filtered_nodes: Vec<RawBluetoothNode> = selected
            .into_iter()
            .map(|i| full_nodes[i].clone())
            .collect();
        assert_eq!(
            normalize_bluetooth_devices(&filtered_nodes),
            normalize_bluetooth_devices(&full_nodes)
        );
    }

    #[test]
    fn two_phase_filter_keeps_fallback_nodes_when_valid_battery_present() {
        let summaries = vec![
            Phase1NodeSummary {
                container_id: None,
                is_connected: None,
                is_present: true,
                is_started: true,
                battery_percent: None,
            },
            Phase1NodeSummary {
                container_id: None,
                is_connected: None,
                is_present: true,
                is_started: true,
                battery_percent: Some(45),
            },
        ];
        assert_eq!(select_phase2_indices(&summaries), vec![0, 1]);
    }

    #[test]
    fn bluetooth_battery_slot_coalesces_drains_and_clears() {
        let slot = BluetoothBatterySlot::new();
        assert!(slot.take().is_none());

        let d1 = BluetoothBatteryDevice {
            dedup_key: "cid:a".into(),
            name: "Device A".into(),
            kind: BluetoothDeviceKind::Mouse,
            battery_percent: 80,
        };
        let d2 = BluetoothBatteryDevice {
            dedup_key: "cid:a".into(),
            name: "Device A".into(),
            kind: BluetoothDeviceKind::Mouse,
            battery_percent: 75,
        };

        // First publish returns true (caller should post WM_WORKER_BLUETOOTH); second coalesces.
        assert!(slot.publish(vec![d1]));
        assert!(!slot.publish(vec![d2.clone()]));

        // Taking drains the latest snapshot and re-arms notification.
        assert_eq!(slot.take(), Some(vec![d2.clone()]));
        assert!(slot.take().is_none());

        assert!(slot.publish(vec![d2]));
        slot.clear();
        assert!(slot.take().is_none());
    }

    #[test]
    fn bluetooth_watch_state_zero_idle_polling_debounce_adaptive_fallback_and_suspend() {
        let t0 = Instant::now();
        let debounce = Duration::from_millis(400);
        let fallback = Duration::from_secs(50);
        let mut st = BluetoothWatchState::new(debounce, fallback, false, true);

        // Initial active state wants immediate baseline scan.
        assert!(st.should_sample(t0));
        assert_eq!(st.next_wait_timeout(t0), Some(Duration::ZERO));

        // Baseline scan returns 0 devices -> emits once, then enters INFINITE wait (zero polling).
        let emitted = st.record_sample(Vec::new(), t0);
        assert_eq!(emitted, Some(Vec::new()));
        assert!(!st.has_connected_devices());
        assert!(!st.should_sample(t0 + Duration::from_secs(3600)));
        assert_eq!(st.next_wait_timeout(t0 + Duration::from_secs(3600)), None);

        // Burst of PnP events -> coalesced trailing-edge debounce.
        let t1 = t0 + Duration::from_secs(10);
        st.on_pnp_event(t1);
        assert!(!st.should_sample(t1 + Duration::from_millis(200)));
        assert_eq!(
            st.next_wait_timeout(t1 + Duration::from_millis(200)),
            Some(Duration::from_millis(200))
        );
        // Second PnP event extends deadline.
        st.on_pnp_event(t1 + Duration::from_millis(200));
        assert!(!st.should_sample(t1 + Duration::from_millis(500)));
        assert!(st.should_sample(t1 + Duration::from_millis(600)));

        // Sample finds 1 connected device -> adaptive 50s fallback refresh activates.
        let hp = BluetoothBatteryDevice {
            dedup_key: "cid:hp".into(),
            name: "Sony WH-1000XM5".into(),
            kind: BluetoothDeviceKind::Headphones,
            battery_percent: 80,
        };
        let t2 = t1 + Duration::from_millis(600);
        assert_eq!(
            st.record_sample(vec![hp.clone()], t2),
            Some(vec![hp.clone()])
        );
        assert!(st.has_connected_devices());
        assert!(!st.should_sample(t2 + Duration::from_secs(30)));
        assert_eq!(
            st.next_wait_timeout(t2 + Duration::from_secs(30)),
            Some(Duration::from_secs(20))
        );
        assert!(st.should_sample(t2 + Duration::from_secs(50)));

        // Identical sample suppresses redundant callback.
        let t3 = t2 + Duration::from_secs(50);
        assert_eq!(st.record_sample(vec![hp.clone()], t3), None);

        // Suspending (hidden/fullscreen) pauses fallback polling (INFINITE wait).
        st.set_suspended(true, t3 + Duration::from_secs(10));
        assert!(st.is_suspended());
        assert_eq!(st.next_wait_timeout(t3 + Duration::from_secs(120)), None);
        assert!(!st.should_sample(t3 + Duration::from_secs(120)));

        // Resuming after >50s with connected device triggers an immediate on-demand refresh.
        st.set_suspended(false, t3 + Duration::from_secs(120));
        assert!(!st.is_suspended());
        assert!(st.should_sample(t3 + Duration::from_secs(120)));

        // Disconnect all devices -> returns to INFINITE wait (zero polling).
        let t4 = t3 + Duration::from_secs(120);
        assert_eq!(st.record_sample(Vec::new(), t4), Some(Vec::new()));
        assert_eq!(st.next_wait_timeout(t4 + Duration::from_secs(10)), None);

        // PnP event arriving while suspended is deferred until resume.
        st.set_suspended(true, t4 + Duration::from_secs(20));
        st.on_pnp_event(t4 + Duration::from_secs(25));
        assert!(!st.should_sample(t4 + Duration::from_secs(30)));
        st.set_suspended(false, t4 + Duration::from_secs(35));
        assert!(st.should_sample(t4 + Duration::from_secs(35)));
    }

    #[test]
    fn bluetooth_pnp_interface_filter_matches_bt_and_rejects_usb() {
        let to_u16 = |s: &str| -> Vec<u16> { s.encode_utf16().collect() };

        // Known BT interface GUID matches even with empty symbolic link
        assert!(is_bluetooth_pnp_interface(
            GUID_BLUETOOTHLE_INTERFACE_U128,
            &[]
        ));
        assert!(is_bluetooth_pnp_interface(GUID_BTHPORT_INTERFACE_U128, &[]));
        // Classic & BLE symbolic links match case-insensitively
        assert!(is_bluetooth_pnp_interface(
            0,
            &to_u16(r"\\?\BTHENUM#Dev_AABBCCDDEEFF#8&1")
        ));
        assert!(is_bluetooth_pnp_interface(
            0,
            &to_u16(r"\\?\BTHLEDEVICE#{0000180f-0000-1000-8000-00805f9b34fb}")
        ));
        assert!(is_bluetooth_pnp_interface(
            0,
            &to_u16(r"\\?\HID#{00001812-0000-1000-8000-00805F9B34FB}_DEV_VID")
        ));
        // Unrelated USB device interface is ignored
        assert!(!is_bluetooth_pnp_interface(
            0,
            &to_u16(r"\\?\USB#VID_046D&PID_C52B#6&1234&0")
        ));
    }

    #[test]
    fn bluetooth_watch_state_handles_on_demand_refresh_suspend_carryover_and_degraded_pnp() {
        let t0 = Instant::now();
        let debounce = Duration::from_millis(400);
        let fallback = Duration::from_secs(50);

        // Starting suspended defers baseline scan until resumed.
        let mut st = BluetoothWatchState::new(debounce, fallback, true, true);
        assert!(st.is_suspended());
        assert!(!st.should_sample(t0));
        assert_eq!(st.next_wait_timeout(t0), None);
        // No-op suspend call and suspended refresh request keep state suspended & dirty.
        st.set_suspended(true, t0);
        st.on_refresh_requested();
        assert!(!st.should_sample(t0));

        // Resume triggers immediate scan.
        st.set_suspended(false, t0);
        assert!(st.should_sample(t0));
        assert_eq!(st.record_sample(Vec::new(), t0), Some(Vec::new()));

        // Active on-demand refresh overrides idle wait immediately.
        let t1 = t0 + Duration::from_secs(5);
        st.on_refresh_requested();
        assert!(st.should_sample(t1));
        assert_eq!(st.next_wait_timeout(t1), Some(Duration::ZERO));

        // Suspending while a refresh/debounce is pending carries dirty flag to next resume.
        st.set_suspended(true, t1);
        assert!(!st.should_sample(t1));
        st.set_suspended(false, t1 + Duration::from_secs(1));
        assert!(st.should_sample(t1 + Duration::from_secs(1)));

        // Degraded PnP mode (pnp_healthy == false) falls back to periodic polling when active.
        let mut degraded = BluetoothWatchState::new(debounce, fallback, false, false);
        assert_eq!(degraded.record_sample(Vec::new(), t0), Some(Vec::new()));
        assert_eq!(
            degraded.next_wait_timeout(t0 + Duration::from_secs(10)),
            Some(Duration::from_secs(40))
        );
        assert!(degraded.should_sample(t0 + Duration::from_secs(50)));

        // Default slot behaves identically to new().
        let slot = BluetoothBatterySlot::default();
        assert!(slot.take().is_none());
    }
}
