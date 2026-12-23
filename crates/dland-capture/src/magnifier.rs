//! 15×15 pixel magnifier loupe sampler, color copy formats, and edge-aware placement.

use dland_core::annotation::{RectI32, Rgba};

use crate::CapturedFrame;

/// Odd grid dimension (15×15 pixels centered on cursor) matching WeChat/Snipaste ergonomics.
pub const MAGNIFIER_GRID: usize = 15;
pub const MAGNIFIER_RADIUS: i32 = (MAGNIFIER_GRID as i32) / 2;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ColorCopyFormat {
    #[default]
    Hex,
    Rgb,
    Hsl,
}

impl ColorCopyFormat {
    pub fn next(self) -> Self {
        match self {
            Self::Hex => Self::Rgb,
            Self::Rgb => Self::Hsl,
            Self::Hsl => Self::Hex,
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::Hex => "HEX",
            Self::Rgb => "RGB",
            Self::Hsl => "HSL",
        }
    }

    pub fn format_color(self, color: Rgba) -> String {
        match self {
            Self::Hex => color.to_hex(),
            Self::Rgb => color.to_rgb_string(),
            Self::Hsl => color.to_hsl_string(),
        }
    }
}

/// Sampled 15×15 pixel neighborhood centered on the cursor in physical coordinates.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MagnifierSnapshot {
    pub virtual_x: i32,
    pub virtual_y: i32,
    pub center_color: Rgba,
    pub formatted_color: String,
    pub format: ColorCopyFormat,
    /// Row-major `MAGNIFIER_GRID * MAGNIFIER_GRID` sampled pixels (`None` = outside monitor).
    pub pixels: [Option<Rgba>; MAGNIFIER_GRID * MAGNIFIER_GRID],
}

impl MagnifierSnapshot {
    pub fn sample(
        frame: &CapturedFrame,
        virtual_x: i32,
        virtual_y: i32,
        format: ColorCopyFormat,
    ) -> Self {
        let mut pixels = [None; MAGNIFIER_GRID * MAGNIFIER_GRID];
        let local_cx = virtual_x - frame.bounds_px.x;
        let local_cy = virtual_y - frame.bounds_px.y;

        for row in 0..MAGNIFIER_GRID {
            let dy = row as i32 - MAGNIFIER_RADIUS;
            for col in 0..MAGNIFIER_GRID {
                let dx = col as i32 - MAGNIFIER_RADIUS;
                let px = local_cx + dx;
                let py = local_cy + dy;
                pixels[row * MAGNIFIER_GRID + col] = frame.pixel_at(px, py);
            }
        }

        let center_idx = (MAGNIFIER_RADIUS as usize) * MAGNIFIER_GRID + (MAGNIFIER_RADIUS as usize);
        let center_color = pixels[center_idx].unwrap_or(Rgba::rgb(0, 0, 0));
        let formatted_color = format.format_color(center_color);

        Self {
            virtual_x,
            virtual_y,
            center_color,
            formatted_color,
            format,
            pixels,
        }
    }
}

/// Places the magnifier loupe near the cursor (monitor-local coordinates), flipping left/up
/// near screen borders so it never clips off-monitor.
pub fn place_magnifier_rect(
    cursor_local_x: i32,
    cursor_local_y: i32,
    monitor_w: i32,
    monitor_h: i32,
    loupe_w: i32,
    loupe_h: i32,
) -> RectI32 {
    let offset = 20;
    let margin = 8;

    let right_x = cursor_local_x + offset;
    let x = if right_x + loupe_w + margin <= monitor_w {
        right_x
    } else {
        let max_x = (monitor_w - loupe_w - margin).max(0);
        let min_x = margin.min(max_x);
        (cursor_local_x - offset - loupe_w).clamp(min_x, max_x)
    };

    let below_y = cursor_local_y + offset;
    let y = if below_y + loupe_h + margin <= monitor_h {
        below_y
    } else {
        let max_y = (monitor_h - loupe_h - margin).max(0);
        let min_y = margin.min(max_y);
        (cursor_local_y - offset - loupe_h).clamp(min_y, max_y)
    };

    RectI32::new(x, y, loupe_w, loupe_h)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_frame(origin_x: i32, origin_y: i32, w: i32, h: i32) -> CapturedFrame {
        let mut bgra = vec![0u8; (w * h * 4) as usize];
        for y in 0..h {
            for x in 0..w {
                let idx = ((y * w + x) * 4) as usize;
                bgra[idx] = (x * 7 % 256) as u8; // B
                bgra[idx + 1] = (y * 11 % 256) as u8; // G
                bgra[idx + 2] = ((x + y) * 5 % 256) as u8; // R
                bgra[idx + 3] = 255;
            }
        }
        CapturedFrame {
            bounds_px: RectI32::new(origin_x, origin_y, w, h),
            dpi_x: 96,
            dpi_y: 96,
            bgra,
            was_hdr_tonemapped: false,
        }
    }

    #[test]
    fn samples_15x15_grid_and_formats_hex_rgb_hsl_on_secondary_monitor() {
        let frame = sample_frame(-1920, 0, 32, 32);
        let snap = MagnifierSnapshot::sample(&frame, -1920 + 10, 12, ColorCopyFormat::Hex);
        assert_eq!(snap.pixels.len(), 225);
        // Center pixel at (10, 12): B=70, G=132, R=110
        assert_eq!(snap.center_color, Rgba::rgb(110, 132, 70));
        assert_eq!(snap.formatted_color, "#6E8446");

        let rgb_fmt = ColorCopyFormat::Hex.next();
        assert_eq!(rgb_fmt, ColorCopyFormat::Rgb);
        assert_eq!(rgb_fmt.format_color(snap.center_color), "rgb(110, 132, 70)");
        let hsl_fmt = rgb_fmt.next();
        assert_eq!(hsl_fmt, ColorCopyFormat::Hsl);
        assert!(hsl_fmt.format_color(snap.center_color).starts_with("hsl("));
        assert_eq!(hsl_fmt.next(), ColorCopyFormat::Hex);
    }

    #[test]
    fn handles_monitor_corner_out_of_bounds_and_flips_loupe_rect() {
        let frame = sample_frame(0, 0, 16, 16);
        let snap = MagnifierSnapshot::sample(&frame, 0, 0, ColorCopyFormat::Hex);
        // Top-left neighbors outside monitor are None, center (0,0) is Some.
        assert!(snap.pixels[0].is_none());
        assert!(snap.pixels[7 * 15 + 7].is_some());

        // Near bottom-right corner flips loupe up and left.
        let r = place_magnifier_rect(1910, 1070, 1920, 1080, 180, 220);
        assert!(r.right() <= 1920);
        assert!(r.bottom() <= 1080);
        assert!(r.x < 1910);
        assert!(r.y < 1070);

        // Narrow monitor smaller than loupe + 2*margin must never panic.
        let tiny = place_magnifier_rect(50, 50, 160, 160, 180, 220);
        assert_eq!(tiny.x, 0);
        assert_eq!(tiny.y, 0);
        let edge = place_magnifier_rect(185, 225, 190, 230, 180, 220);
        assert!(edge.x >= 0 && edge.y >= 0);
    }
}
