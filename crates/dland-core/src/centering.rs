//! Physical multi-monitor targeting and DPI-aware island centering.
//!
//! Ported from Shima's `WindowCentering.cs`: centers horizontally in physical
//! pixels inside the monitor work area and anchors at the top edge.

use crate::annotation::RectI32;
use crate::config::{IslandHorizontalAnchor, IslandScalePreset, MonitorTargetMode};

/// Platform-neutral monitor geometry and effective DPI descriptor.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MonitorDescriptor {
    pub device_name: String,
    pub monitor_rect: RectI32,
    pub work_rect: RectI32,
    pub dpi_x: u32,
    pub dpi_y: u32,
    pub is_primary: bool,
}

impl MonitorDescriptor {
    pub fn dpi_scale_x(&self) -> f64 {
        if self.dpi_x == 0 {
            1.0
        } else {
            self.dpi_x as f64 / 96.0
        }
    }

    pub fn dpi_scale_y(&self) -> f64 {
        if self.dpi_y == 0 {
            self.dpi_scale_x()
        } else {
            self.dpi_y as f64 / 96.0
        }
    }
}

/// Cached snapshot of enumerated monitors with lazy fill and explicit topology refresh.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct MonitorSnapshotCache {
    monitors: Vec<MonitorDescriptor>,
}

impl MonitorSnapshotCache {
    pub fn new(monitors: Vec<MonitorDescriptor>) -> Self {
        Self { monitors }
    }

    pub fn as_slice(&self) -> &[MonitorDescriptor] {
        &self.monitors
    }

    /// Replaces the cached snapshot with freshly enumerated monitors.
    pub fn refresh_with<F>(&mut self, enumerate: F) -> &[MonitorDescriptor]
    where
        F: FnOnce() -> Vec<MonitorDescriptor>,
    {
        self.monitors = enumerate();
        &self.monitors
    }

    /// Returns cached monitors, lazily invoking `enumerate` once when the cache is empty.
    pub fn get_or_load<F>(&mut self, enumerate: F) -> &[MonitorDescriptor]
    where
        F: FnOnce() -> Vec<MonitorDescriptor>,
    {
        if self.monitors.is_empty() {
            self.monitors = enumerate();
        }
        &self.monitors
    }
}

/// Finds the monitor matching `active_device`, falling back to the primary monitor or first monitor.
pub fn find_active_monitor<'a>(
    monitors: &'a [MonitorDescriptor],
    active_device: &str,
) -> Option<&'a MonitorDescriptor> {
    monitors
        .iter()
        .find(|m| m.device_name == active_device)
        .or_else(|| monitors.iter().find(|m| m.is_primary))
        .or_else(|| monitors.first())
}

/// Selects the target monitor according to user policy, falling back to primary or first.
pub fn select_target_monitor<'a>(
    monitors: &'a [MonitorDescriptor],
    mode: MonitorTargetMode,
    specific_device: Option<&str>,
    cursor_px: Option<(i32, i32)>,
) -> Option<&'a MonitorDescriptor> {
    if monitors.is_empty() {
        return None;
    }

    let primary = || {
        monitors
            .iter()
            .find(|m| m.is_primary)
            .or_else(|| monitors.first())
    };

    match mode {
        MonitorTargetMode::Primary => primary(),
        MonitorTargetMode::Specific => specific_device
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .and_then(|name| {
                monitors
                    .iter()
                    .find(|m| m.device_name.eq_ignore_ascii_case(name))
            })
            .or_else(primary),
        MonitorTargetMode::FollowCursor => cursor_px
            .and_then(|(cx, cy)| monitors.iter().find(|m| m.monitor_rect.contains(cx, cy)))
            .or_else(primary),
    }
}

/// Calculates the physical pixel window rectangle for the island overlay,
/// anchored horizontally (`Left` / `Center` / `Right`) with DPI- and scale-aware
/// X/Y offsets strictly clamped inside `monitor.work_rect`.
pub fn calculate_island_window_rect(
    monitor: &MonitorDescriptor,
    window_w_dip: f64,
    window_h_dip: f64,
    scale_preset: IslandScalePreset,
    anchor: IslandHorizontalAnchor,
    offset_x_dip: i32,
    offset_y_dip: i32,
) -> RectI32 {
    let scale_x = monitor.dpi_scale_x() * scale_preset.factor();
    let scale_y = monitor.dpi_scale_y() * scale_preset.factor();
    let w_px = (window_w_dip * scale_x).round().max(1.0) as i32;
    let h_px = (window_h_dip * scale_y).round().max(1.0) as i32;

    let base_x = match anchor {
        IslandHorizontalAnchor::Left => monitor.work_rect.x,
        IslandHorizontalAnchor::Center => {
            monitor.work_rect.x + (monitor.work_rect.width - w_px) / 2
        }
        IslandHorizontalAnchor::Right => monitor.work_rect.right() - w_px,
    };
    let dx_px = (offset_x_dip as f64 * scale_x).round() as i32;
    let dy_px = (offset_y_dip as f64 * scale_y).round() as i32;

    let min_x = monitor.work_rect.x;
    let max_x = monitor
        .work_rect
        .x
        .saturating_add((monitor.work_rect.width - w_px).max(0));
    let x = base_x.saturating_add(dx_px).clamp(min_x, max_x);

    let min_y = monitor.work_rect.y;
    let max_y = monitor
        .work_rect
        .y
        .saturating_add((monitor.work_rect.height - h_px).max(0));
    let y = monitor
        .work_rect
        .y
        .saturating_add(dy_px)
        .clamp(min_y, max_y);

    RectI32::new(x, y, w_px, h_px)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_monitors() -> Vec<MonitorDescriptor> {
        vec![
            MonitorDescriptor {
                device_name: r"\\.\DISPLAY1".into(),
                monitor_rect: RectI32::new(0, 0, 1920, 1080),
                work_rect: RectI32::new(0, 0, 1920, 1040),
                dpi_x: 96,
                dpi_y: 96,
                is_primary: true,
            },
            MonitorDescriptor {
                device_name: r"\\.\DISPLAY2".into(),
                monitor_rect: RectI32::new(1920, 0, 2560, 1440),
                work_rect: RectI32::new(1920, 0, 2560, 1400),
                dpi_x: 144,
                dpi_y: 144,
                is_primary: false,
            },
        ]
    }

    #[test]
    fn selects_primary_specific_fallback_and_follow_cursor() {
        let ms = sample_monitors();
        assert_eq!(
            select_target_monitor(&ms, MonitorTargetMode::Primary, None, None)
                .unwrap()
                .device_name,
            r"\\.\DISPLAY1"
        );
        assert_eq!(
            select_target_monitor(
                &ms,
                MonitorTargetMode::Specific,
                Some(r"\\.\DISPLAY2"),
                None
            )
            .unwrap()
            .device_name,
            r"\\.\DISPLAY2"
        );
        assert_eq!(
            select_target_monitor(
                &ms,
                MonitorTargetMode::Specific,
                Some(r"\\.\DISPLAY99"),
                None
            )
            .unwrap()
            .device_name,
            r"\\.\DISPLAY1"
        );
        assert_eq!(
            select_target_monitor(
                &ms,
                MonitorTargetMode::FollowCursor,
                None,
                Some((2200, 400))
            )
            .unwrap()
            .device_name,
            r"\\.\DISPLAY2"
        );
    }

    #[test]
    fn centers_physically_at_100_150_and_200_percent_dpi() {
        let m100 = MonitorDescriptor {
            device_name: "M1".into(),
            monitor_rect: RectI32::new(0, 0, 1920, 1080),
            work_rect: RectI32::new(0, 0, 1920, 1040),
            dpi_x: 96,
            dpi_y: 96,
            is_primary: true,
        };
        let r100 = calculate_island_window_rect(
            &m100,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Center,
            0,
            0,
        );
        assert_eq!(r100, RectI32::new(520, 0, 880, 168));

        let m150 = MonitorDescriptor {
            dpi_x: 144,
            dpi_y: 144,
            monitor_rect: RectI32::new(0, 0, 2880, 1800),
            work_rect: RectI32::new(0, 0, 2880, 1740),
            ..m100.clone()
        };
        let r150 = calculate_island_window_rect(
            &m150,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Center,
            0,
            0,
        );
        assert_eq!(r150.width, 1320);
        assert_eq!(r150.height, 252);
        assert_eq!(r150.x, 780);
        assert_eq!(m150.work_rect.right() - r150.right(), r150.x);

        let m200 = MonitorDescriptor {
            dpi_x: 192,
            dpi_y: 192,
            monitor_rect: RectI32::new(0, 0, 3840, 2160),
            work_rect: RectI32::new(0, 0, 3840, 2080),
            ..m100
        };
        let r200 = calculate_island_window_rect(
            &m200,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Center,
            0,
            0,
        );
        assert_eq!(r200.width, 1760);
        assert_eq!(r200.height, 336);
        assert_eq!(r200.x, 1040);
    }

    #[test]
    fn anchors_and_offsets_scale_by_dpi_and_clamp_to_work_rect() {
        let m96 = MonitorDescriptor {
            device_name: "M96".into(),
            monitor_rect: RectI32::new(0, 0, 1920, 1080),
            work_rect: RectI32::new(0, 40, 1920, 1000),
            dpi_x: 96,
            dpi_y: 96,
            is_primary: true,
        };
        // Left anchor + positive offsets
        let left = calculate_island_window_rect(
            &m96,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Left,
            30,
            12,
        );
        assert_eq!(left, RectI32::new(30, 52, 880, 168));

        // Right anchor + negative X offset + positive Y offset
        let right = calculate_island_window_rect(
            &m96,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Right,
            -40,
            20,
        );
        assert_eq!(right, RectI32::new(1920 - 880 - 40, 60, 880, 168));

        // Secondary 144 DPI monitor with non-zero origin and Large scale preset (1.15x)
        let m144 = MonitorDescriptor {
            device_name: "M144".into(),
            monitor_rect: RectI32::new(1920, 0, 2560, 1440),
            work_rect: RectI32::new(1920, 0, 2560, 1400),
            dpi_x: 144,
            dpi_y: 144,
            is_primary: false,
        };
        // Effective scale = 1.5 * 1.15 = 1.725
        let r_scaled = calculate_island_window_rect(
            &m144,
            880.0,
            168.0,
            IslandScalePreset::Large,
            IslandHorizontalAnchor::Center,
            100,
            20,
        );
        let expected_w = (880.0 * 1.725_f64).round() as i32;
        let expected_h = (168.0 * 1.725_f64).round() as i32;
        let expected_dx = (100.0 * 1.725_f64).round() as i32;
        let expected_dy = (20.0 * 1.725_f64).round() as i32;
        assert_eq!(r_scaled.width, expected_w);
        assert_eq!(r_scaled.height, expected_h);
        assert_eq!(r_scaled.x, 1920 + (2560 - expected_w) / 2 + expected_dx);
        assert_eq!(r_scaled.y, expected_dy);

        // Extreme negative / positive offsets must clamp strictly within work_rect.
        let clamped_min = calculate_island_window_rect(
            &m144,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Left,
            -5000,
            -500,
        );
        assert_eq!(clamped_min.x, m144.work_rect.x);
        assert_eq!(clamped_min.y, m144.work_rect.y);

        let clamped_max = calculate_island_window_rect(
            &m144,
            880.0,
            168.0,
            IslandScalePreset::Standard,
            IslandHorizontalAnchor::Right,
            5000,
            5000,
        );
        assert_eq!(clamped_max.right(), m144.work_rect.right());
        assert_eq!(clamped_max.bottom(), m144.work_rect.bottom());
    }

    #[test]
    fn monitor_cache_hits_lazily_loads_empty_and_refreshes_topology() {
        let initial = sample_monitors();
        let mut cache = MonitorSnapshotCache::new(initial.clone());
        let mut enum_calls = 0usize;

        // Cache hit: enumerator must not be called.
        let cached = cache.get_or_load(|| {
            enum_calls += 1;
            Vec::new()
        });
        assert_eq!(cached, initial.as_slice());
        assert_eq!(enum_calls, 0);

        // Topology refresh overwrites cached snapshot.
        let updated = vec![MonitorDescriptor {
            device_name: r"\\.\DISPLAY3".into(),
            monitor_rect: RectI32::new(0, 0, 3840, 2160),
            work_rect: RectI32::new(0, 0, 3840, 2100),
            dpi_x: 192,
            dpi_y: 192,
            is_primary: true,
        }];
        let refreshed = cache.refresh_with(|| {
            enum_calls += 1;
            updated.clone()
        });
        assert_eq!(refreshed, updated.as_slice());
        assert_eq!(cache.as_slice(), updated.as_slice());
        assert_eq!(enum_calls, 1);

        // Empty cache lazily loads and retries if a transitional enumeration returns empty.
        let mut empty_cache = MonitorSnapshotCache::default();
        assert!(empty_cache.get_or_load(Vec::new).is_empty());
        let loaded = empty_cache.get_or_load(|| {
            enum_calls += 1;
            initial.clone()
        });
        assert_eq!(loaded, initial.as_slice());
        assert_eq!(enum_calls, 2);

        // Subsequent reads hit cache without enumerating again.
        let still_cached = empty_cache.get_or_load(|| {
            enum_calls += 1;
            Vec::new()
        });
        assert_eq!(still_cached, initial.as_slice());
        assert_eq!(enum_calls, 2);
    }

    #[test]
    fn find_active_monitor_matches_device_and_falls_back_to_primary_or_first() {
        let ms = sample_monitors();

        // Exact device match (non-primary).
        assert_eq!(
            find_active_monitor(&ms, r"\\.\DISPLAY2")
                .unwrap()
                .device_name,
            r"\\.\DISPLAY2"
        );

        // Mismatched device falls back to primary even when primary is not first.
        let reversed = vec![ms[1].clone(), ms[0].clone()];
        assert_eq!(
            find_active_monitor(&reversed, r"\\.\DISPLAY99")
                .unwrap()
                .device_name,
            r"\\.\DISPLAY1"
        );

        // When no monitor is marked primary, falls back to the first monitor.
        let no_primary = vec![
            MonitorDescriptor {
                is_primary: false,
                ..ms[1].clone()
            },
            MonitorDescriptor {
                is_primary: false,
                ..ms[0].clone()
            },
        ];
        assert_eq!(
            find_active_monitor(&no_primary, r"\\.\DISPLAY99")
                .unwrap()
                .device_name,
            r"\\.\DISPLAY2"
        );

        // Empty list returns None.
        assert!(find_active_monitor(&[], r"\\.\DISPLAY1").is_none());
    }
}
