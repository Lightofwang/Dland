//! Battery, AC charging, and Windows 10/11 Energy Saver provider.

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

/// Normalized power snapshot sampled from `GetSystemPowerStatus`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PowerSnapshot {
    pub has_battery: bool,
    pub on_ac: bool,
    pub charging: bool,
    pub percent: u8,
    pub energy_saver: bool,
    pub remaining_seconds: Option<u32>,
}

impl Default for PowerSnapshot {
    fn default() -> Self {
        Self {
            has_battery: false,
            on_ac: true,
            charging: false,
            percent: 100,
            energy_saver: false,
            remaining_seconds: None,
        }
    }
}

impl PowerSnapshot {
    pub fn battery_glyph(&self) -> &'static str {
        if !self.has_battery {
            return "\u{E83E}"; // PowerButton / AC
        }
        if self.charging {
            return "\u{E85A}"; // BatteryCharging
        }
        if self.energy_saver {
            return "\u{EBB5}"; // BatterySaver
        }
        match self.percent {
            0..=10 => "\u{E850}",
            11..=25 => "\u{E852}",
            26..=50 => "\u{E855}",
            51..=80 => "\u{E857}",
            _ => "\u{E83F}",
        }
    }

    pub fn summary_title(&self, lang: UiLanguage) -> String {
        if !self.has_battery {
            return match lang {
                UiLanguage::Zh => "交流电源供电".into(),
                UiLanguage::En => "AC Power".into(),
            };
        }
        if self.energy_saver {
            match lang {
                UiLanguage::Zh => format!("节能模式 · {}%", self.percent),
                UiLanguage::En => format!("Energy Saver · {}%", self.percent),
            }
        } else if self.charging {
            match lang {
                UiLanguage::Zh => format!("正在充电 {}%", self.percent),
                UiLanguage::En => format!("Charging {}%", self.percent),
            }
        } else if self.on_ac {
            match lang {
                UiLanguage::Zh => format!("已接通电源 {}%", self.percent),
                UiLanguage::En => format!("Plugged in {}%", self.percent),
            }
        } else {
            match lang {
                UiLanguage::Zh => format!("电池电量 {}%", self.percent),
                UiLanguage::En => format!("Battery {}%", self.percent),
            }
        }
    }

    pub fn summary_subtitle(&self, lang: UiLanguage) -> Option<String> {
        if !self.has_battery {
            return Some(match lang {
                UiLanguage::Zh => "未检测到电池".into(),
                UiLanguage::En => "No battery detected".into(),
            });
        }
        if let Some(secs) = self.remaining_seconds
            && !self.on_ac
            && secs >= 60
        {
            let h = secs / 3600;
            let m = (secs % 3600) / 60;
            return Some(match lang {
                UiLanguage::Zh if h > 0 => format!("预计剩余 {h} 小时 {m} 分"),
                UiLanguage::Zh => format!("预计剩余 {m} 分钟"),
                UiLanguage::En if h > 0 => format!("{h}h {m}m remaining"),
                UiLanguage::En => format!("{m}m remaining"),
            });
        }
        if self.energy_saver {
            Some(match lang {
                UiLanguage::Zh => "Windows 省电模式已开启".into(),
                UiLanguage::En => "Windows Energy Saver ON".into(),
            })
        } else if self.percent <= 20 && !self.on_ac {
            Some(match lang {
                UiLanguage::Zh => "电量偏低，请及时充电".into(),
                UiLanguage::En => "Low battery — plug in soon".into(),
            })
        } else {
            None
        }
    }
}

/// Event emitted when AC state, Energy Saver, or low-battery threshold changes.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PowerEvent {
    PluggedIn(u8),
    Unplugged(u8),
    EnergySaverChanged(bool, u8),
    LowBattery(u8),
    CriticalBattery(u8),
}

pub struct PowerProvider {
    running: bool,
    last: Option<PowerSnapshot>,
    low_notified: bool,
    critical_notified: bool,
    active: Option<IslandActivity>,
}

impl Default for PowerProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl PowerProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            last: None,
            low_notified: false,
            critical_notified: false,
            active: None,
        }
    }

    pub fn snapshot(&self) -> Option<&PowerSnapshot> {
        self.last.as_ref()
    }

    /// Feeds a new power sample and returns a high-priority transient activity if a notable
    /// transition occurred (AC plug/unplug, Energy Saver toggle, or <=20%/<=10% battery).
    pub fn update_sample(
        &mut self,
        snap: PowerSnapshot,
        lang: UiLanguage,
    ) -> Option<(PowerEvent, IslandActivity)> {
        let mut event: Option<PowerEvent> = None;
        if let Some(prev) = &self.last {
            if snap.has_battery && snap.on_ac != prev.on_ac {
                event = Some(if snap.on_ac {
                    PowerEvent::PluggedIn(snap.percent)
                } else {
                    PowerEvent::Unplugged(snap.percent)
                });
            } else if snap.energy_saver != prev.energy_saver {
                event = Some(PowerEvent::EnergySaverChanged(
                    snap.energy_saver,
                    snap.percent,
                ));
            } else if snap.has_battery && !snap.on_ac {
                if snap.percent <= 10 && !self.critical_notified {
                    self.critical_notified = true;
                    self.low_notified = true;
                    event = Some(PowerEvent::CriticalBattery(snap.percent));
                } else if snap.percent <= 20 && !self.low_notified {
                    self.low_notified = true;
                    event = Some(PowerEvent::LowBattery(snap.percent));
                }
            }
        }
        if snap.on_ac || snap.percent > 25 {
            self.low_notified = false;
            self.critical_notified = false;
        }

        let act = event
            .as_ref()
            .map(|ev| build_power_activity(ev, &snap, lang));
        self.last = Some(snap);
        if let Some(a) = &act {
            self.active = Some(a.clone());
        }
        event.zip(act)
    }

    /// Builds a resident/pinned activity card for the toolbar `power` button.
    pub fn build_panel_activity(&self, lang: UiLanguage) -> IslandActivity {
        let snap = self.last.clone().unwrap_or_default();
        let mut act = IslandActivity::new("power:panel", "power", snap.summary_title(lang));
        act.priority = ActivityPriority::Normal;
        act.glyph = snap.battery_glyph().to_string();
        act.subtitle = snap.summary_subtitle(lang);
        act.progress = if snap.has_battery {
            Some(f64::from(snap.percent.min(100)) / 100.0)
        } else {
            None
        };
        act
    }
}

fn build_power_activity(ev: &PowerEvent, snap: &PowerSnapshot, lang: UiLanguage) -> IslandActivity {
    let (id, title, priority, dur_ms) = match ev {
        PowerEvent::PluggedIn(p) => (
            "power:ac:on",
            match lang {
                UiLanguage::Zh => format!("已接通电源 {p}%"),
                UiLanguage::En => format!("Charging {p}%"),
            },
            ActivityPriority::High,
            2_800,
        ),
        PowerEvent::Unplugged(p) => (
            "power:ac:off",
            match lang {
                UiLanguage::Zh => format!("已切换电池供电 {p}%"),
                UiLanguage::En => format!("On battery {p}%"),
            },
            ActivityPriority::Normal,
            2_400,
        ),
        PowerEvent::EnergySaverChanged(on, p) => (
            "power:saver",
            match (lang, *on) {
                (UiLanguage::Zh, true) => format!("节能模式已开启 · {p}%"),
                (UiLanguage::Zh, false) => format!("节能模式已关闭 · {p}%"),
                (UiLanguage::En, true) => format!("Energy Saver ON · {p}%"),
                (UiLanguage::En, false) => format!("Energy Saver OFF · {p}%"),
            },
            ActivityPriority::High,
            2_600,
        ),
        PowerEvent::LowBattery(p) => (
            "power:low",
            match lang {
                UiLanguage::Zh => format!("电量不足 {p}%"),
                UiLanguage::En => format!("Low Battery {p}%"),
            },
            ActivityPriority::High,
            4_500,
        ),
        PowerEvent::CriticalBattery(p) => (
            "power:critical",
            match lang {
                UiLanguage::Zh => format!("电量严重不足 {p}%"),
                UiLanguage::En => format!("Critical Battery {p}%"),
            },
            ActivityPriority::Critical,
            6_000,
        ),
    };
    let mut act = IslandActivity::new(id, "power", title);
    act.priority = priority;
    act.glyph = snap.battery_glyph().to_string();
    act.subtitle = snap.summary_subtitle(lang);
    act.progress = if snap.has_battery {
        Some(f64::from(snap.percent.min(100)) / 100.0)
    } else {
        None
    };
    act.wants_main_slot = true;
    act.auto_dismiss_after_ms = Some(dur_ms);
    act
}

impl IslandProvider for PowerProvider {
    fn id(&self) -> &'static str {
        "power"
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
    use windows::Win32::System::Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS};

    use super::PowerSnapshot;

    /// Samples current battery, AC, and Windows 10/11 Energy Saver state via `GetSystemPowerStatus`.
    pub fn sample_power_status() -> Option<PowerSnapshot> {
        let mut status = SYSTEM_POWER_STATUS::default();
        unsafe { GetSystemPowerStatus(&mut status) }.ok()?;
        let has_battery = (status.BatteryFlag & 128) == 0 && status.BatteryFlag != 255;
        let on_ac = status.ACLineStatus == 1;
        let charging = (status.BatteryFlag & 8) != 0;
        let percent = if status.BatteryLifePercent <= 100 {
            status.BatteryLifePercent
        } else if !has_battery {
            100
        } else {
            0
        };
        let energy_saver = status.SystemStatusFlag != 0;
        let remaining_seconds = if status.BatteryLifeTime != u32::MAX {
            Some(status.BatteryLifeTime)
        } else {
            None
        };
        Some(PowerSnapshot {
            has_battery,
            on_ac,
            charging,
            percent,
            energy_saver,
            remaining_seconds,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn emits_events_on_ac_energy_saver_and_low_battery_transitions() {
        let mut prov = PowerProvider::new();
        prov.start();
        let base = PowerSnapshot {
            has_battery: true,
            on_ac: false,
            charging: false,
            percent: 45,
            energy_saver: false,
            remaining_seconds: Some(5400),
        };
        // Initial sample seeds state without spurious toast
        assert!(prov.update_sample(base.clone(), UiLanguage::Zh).is_none());

        // Plugging in triggers PluggedIn
        let mut plugged = base.clone();
        plugged.on_ac = true;
        plugged.charging = true;
        let (ev, act) = prov.update_sample(plugged, UiLanguage::Zh).unwrap();
        assert_eq!(ev, PowerEvent::PluggedIn(45));
        assert!(act.title.contains("45%"));

        // Energy saver toggle triggers EnergySaverChanged
        let mut saver = base.clone();
        saver.on_ac = true;
        saver.energy_saver = true;
        let (ev2, _) = prov.update_sample(saver, UiLanguage::En).unwrap();
        assert_eq!(ev2, PowerEvent::EnergySaverChanged(true, 45));

        // Dropping to 15% on battery triggers LowBattery once
        let mut low = base.clone();
        low.percent = 15;
        let _ = prov.update_sample(
            PowerSnapshot {
                percent: 25,
                ..base.clone()
            },
            UiLanguage::Zh,
        );
        let (ev3, _) = prov.update_sample(low.clone(), UiLanguage::Zh).unwrap();
        assert_eq!(ev3, PowerEvent::LowBattery(15));
        assert!(prov.update_sample(low, UiLanguage::Zh).is_none());
    }
}
