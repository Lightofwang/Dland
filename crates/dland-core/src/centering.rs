//! Physical multi-monitor targeting and DPI-aware island centering.
//!
//! Ported from Shima's `WindowCentering.cs`: centers horizontally in physical
//! pixels inside the monitor work area and anchors at the top edge.

use crate::annotation::RectI32;
use crate::config::{IslandScalePreset, MonitorTargetMode};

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
/// centered horizontally inside `monitor.work_rect` and anchored to `work_rect.y`.
pub fn calculate_island_window_rect(
    monitor: &MonitorDescriptor,
    window_w_dip: f64,
    window_h_dip: f64,
    scale_preset: IslandScalePreset,
) -> RectI32 {
    let scale_x = monitor.dpi_scale_x() * scale_preset.factor();
    let scale_y = monitor.dpi_scale_y() * scale_preset.factor();
    let w_px = (window_w_dip * scale_x).round().max(1.0) as i32;
    let h_px = (window_h_dip * scale_y).round().max(1.0) as i32;
    let x = monitor.work_rect.x + (monitor.work_rect.width - w_px) / 2;
    let y = monitor.work_rect.y;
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
        let r100 = calculate_island_window_rect(&m100, 880.0, 168.0, IslandScalePreset::Standard);
        assert_eq!(r100, RectI32::new(520, 0, 880, 168));

        let m150 = MonitorDescriptor {
            dpi_x: 144,
            dpi_y: 144,
            monitor_rect: RectI32::new(0, 0, 2880, 1800),
            work_rect: RectI32::new(0, 0, 2880, 1740),
            ..m100.clone()
        };
        let r150 = calculate_island_window_rect(&m150, 880.0, 168.0, IslandScalePreset::Standard);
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
        let r200 = calculate_island_window_rect(&m200, 880.0, 168.0, IslandScalePreset::Standard);
        assert_eq!(r200.width, 1760);
        assert_eq!(r200.height, 336);
        assert_eq!(r200.x, 1040);
    }
}
