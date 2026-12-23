//! Window & UI Automation child-control edge snapping geometry and candidate ranking.

use dland_core::annotation::RectI32;

const MIN_SNAP_EXTENT_PX: i32 = 8;

/// A candidate snap rectangle collected from DWM top-level windows or UIA child controls.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SnapCandidate {
    pub rect: RectI32,
    /// Lower Z-order is closer to the foreground (0 = topmost).
    pub z_order: usize,
    /// `true` when discovered via UI Automation element tree inside a window.
    pub is_uia_control: bool,
}

/// Intersects `a` with `b`, returning `None` if the intersection is empty.
pub fn intersect_rect(a: RectI32, b: RectI32) -> Option<RectI32> {
    let left = a.x.max(b.x);
    let top = a.y.max(b.y);
    let right = a.right().min(b.right());
    let bottom = a.bottom().min(b.bottom());
    let w = right - left;
    let h = bottom - top;
    if w > 0 && h > 0 {
        Some(RectI32::new(left, top, w, h))
    } else {
        None
    }
}

/// Picks the best snap rectangle under `(cursor_x, cursor_y)` in virtual screen coordinates:
/// 1. Finds the topmost DWM window containing the cursor (clipped to `monitor_bounds`).
/// 2. If a valid UIA child control under the cursor fits within that topmost window (with small
///    border tolerance), prefers the smallest-area UIA control for surgical sub-element snapping.
/// 3. Falls back to the topmost DWM window, or finally the full `monitor_bounds`.
pub fn pick_snap_rect(
    windows: &[SnapCandidate],
    uia_controls: &[SnapCandidate],
    cursor_x: i32,
    cursor_y: i32,
    monitor_bounds: RectI32,
) -> RectI32 {
    let top_window = windows
        .iter()
        .filter(|c| !c.is_uia_control)
        .filter_map(|c| {
            let clipped = intersect_rect(c.rect, monitor_bounds)?;
            if clipped.width >= MIN_SNAP_EXTENT_PX
                && clipped.height >= MIN_SNAP_EXTENT_PX
                && clipped.contains(cursor_x, cursor_y)
            {
                Some((c.z_order, clipped))
            } else {
                None
            }
        })
        .min_by_key(|(z, _)| *z)
        .map(|(_, rect)| rect);

    let clip_scope = top_window.unwrap_or(monitor_bounds);
    let scope_area = (clip_scope.width as i64) * (clip_scope.height as i64);

    let best_uia = uia_controls
        .iter()
        .filter_map(|c| {
            let clipped = intersect_rect(c.rect, clip_scope)?;
            if clipped.width >= MIN_SNAP_EXTENT_PX
                && clipped.height >= MIN_SNAP_EXTENT_PX
                && clipped.contains(cursor_x, cursor_y)
            {
                let area = (clipped.width as i64) * (clipped.height as i64);
                // Ignore UIA nodes that are essentially identical to the full window or tiny noise.
                if area < scope_area {
                    Some((area, clipped))
                } else {
                    None
                }
            } else {
                None
            }
        })
        .min_by_key(|(area, _)| *area)
        .map(|(_, rect)| rect);

    best_uia.or(top_window).unwrap_or(monitor_bounds)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn picks_topmost_window_and_prefers_smaller_uia_subcontrol() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        let windows = vec![
            SnapCandidate {
                rect: RectI32::new(100, 100, 800, 600),
                z_order: 1,
                is_uia_control: false,
            },
            SnapCandidate {
                rect: RectI32::new(200, 150, 500, 400),
                z_order: 0,
                is_uia_control: false,
            },
        ];
        // Without UIA controls, picks z_order 0 window.
        assert_eq!(
            pick_snap_rect(&windows, &[], 300, 250, monitor),
            RectI32::new(200, 150, 500, 400)
        );

        // With UIA button inside z_order 0 window, snaps to the button.
        let uia = vec![
            SnapCandidate {
                rect: RectI32::new(220, 170, 460, 80),
                z_order: 0,
                is_uia_control: true,
            },
            SnapCandidate {
                rect: RectI32::new(260, 190, 120, 36),
                z_order: 0,
                is_uia_control: true,
            },
        ];
        assert_eq!(
            pick_snap_rect(&windows, &uia, 300, 200, monitor),
            RectI32::new(260, 190, 120, 36)
        );

        // Outside all windows falls back to full monitor.
        assert_eq!(pick_snap_rect(&windows, &uia, 10, 10, monitor), monitor);
    }

    #[test]
    fn clips_offscreen_window_and_ignores_degenerate_controls() {
        let monitor = RectI32::new(1920, 0, 1920, 1080);
        let windows = vec![SnapCandidate {
            rect: RectI32::new(1800, 100, 400, 300),
            z_order: 0,
            is_uia_control: false,
        }];
        let tiny_uia = vec![SnapCandidate {
            rect: RectI32::new(1950, 150, 3, 3),
            z_order: 0,
            is_uia_control: true,
        }];
        assert_eq!(
            pick_snap_rect(&windows, &tiny_uia, 1951, 151, monitor),
            RectI32::new(1920, 100, 280, 300)
        );
    }
}
