//! Direct3D 11 + Direct2D 1.1 + DirectWrite + DirectComposition renderer for DLAND.
//!
//! No Skia or software rasterizer bloat: relies exclusively on Windows inbox
//! graphics DLLs (`d3d11.dll`, `d2d1.dll`, `dwrite.dll`, `dcomp.dll`, `dxgi.dll`).

use dland_core::activity::ActivitySet;
use dland_core::annotation::Rgba;
use dland_core::rolling_clock::RollingChar;
use dland_core::squircle::RectF64;
use thiserror::Error;

#[cfg(windows)]
pub mod d2d_draw;
#[cfg(windows)]
pub mod dcomp_backend;

#[derive(Debug, Error)]
pub enum RenderError {
    #[error("graphics API error: {0}")]
    Api(String),
    #[error("graphics device lost: {0}")]
    DeviceLost(String),
}

/// Adaptive dark/light surface palette matching Shima's high-contrast island aesthetic.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ThemePalette {
    pub is_light: bool,
    pub surface: Rgba,
    pub border: Rgba,
    pub text_primary: Rgba,
    pub text_secondary: Rgba,
    pub text_muted: Rgba,
    pub accent: Rgba,
    pub toolbar_card_fill: Rgba,
    pub toolbar_card_fill_hover: Rgba,
    pub toolbar_card_fill_active: Rgba,
    pub toolbar_card_stroke: Rgba,
    pub toolbar_card_stroke_active: Rgba,
    pub toolbar_glyph_idle: Rgba,
    pub toolbar_glyph_active: Rgba,
    pub toolbar_glyph_disabled: Rgba,
}

impl ThemePalette {
    pub const DARK: Self = Self {
        is_light: false,
        surface: Rgba::rgba(0x00, 0x00, 0x00, 0xFA),
        border: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x29),
        text_primary: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xED),
        text_secondary: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xA6),
        text_muted: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x73),
        accent: Rgba::rgb(0x10, 0xAE, 0xFF),
        toolbar_card_fill: Rgba::rgba(0x1C, 0x1C, 0x1E, 0x0D),
        toolbar_card_fill_hover: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x24),
        toolbar_card_fill_active: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x1F),
        toolbar_card_stroke: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x29),
        toolbar_card_stroke_active: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x66),
        toolbar_glyph_idle: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xB8),
        toolbar_glyph_active: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xF2),
        toolbar_glyph_disabled: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x3D),
    };

    pub const LIGHT: Self = Self {
        is_light: true,
        surface: Rgba::rgba(0xF6, 0xF5, 0xF0, 0xF8),
        border: Rgba::rgba(0x14, 0x14, 0x13, 0x1F),
        text_primary: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xEB),
        text_secondary: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xA6),
        text_muted: Rgba::rgba(0x1D, 0x1D, 0x1F, 0x73),
        accent: Rgba::rgb(0x07, 0xC1, 0x60),
        toolbar_card_fill: Rgba::rgba(0x00, 0x00, 0x00, 0x0A),
        toolbar_card_fill_hover: Rgba::rgba(0x00, 0x00, 0x00, 0x1F),
        toolbar_card_fill_active: Rgba::rgba(0x00, 0x00, 0x00, 0x18),
        toolbar_card_stroke: Rgba::rgba(0x00, 0x00, 0x00, 0x1F),
        toolbar_card_stroke_active: Rgba::rgba(0x00, 0x00, 0x00, 0x4D),
        toolbar_glyph_idle: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xB3),
        toolbar_glyph_active: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xF5),
        toolbar_glyph_disabled: Rgba::rgba(0x1D, 0x1D, 0x1F, 0x47),
    };
}

#[derive(Debug, Clone)]
pub struct ToolbarButtonState {
    pub rect: RectF64,
    pub glyph: String,
    pub hovered: bool,
    pub active: bool,
    pub disabled: bool,
}

#[derive(Debug, Clone)]
pub struct ToolbarRenderState {
    pub shell_rect: RectF64,
    pub buttons: Vec<ToolbarButtonState>,
    pub scale: f64,
    pub opacity: f64,
}

#[derive(Debug, Clone)]
pub struct ExpandedClockView {
    pub time_hms: String,
    pub date_text: String,
    pub utc_offset: String,
    pub zone_name: String,
}

/// CPU BGRA8 thumbnail image cached on GPU per `revision` (used by screenshot capsule & media art).
#[derive(Debug, Clone)]
pub struct ThumbnailPreview {
    pub revision: u64,
    pub width: u32,
    pub height: u32,
    pub bgra: std::sync::Arc<[u8]>,
}

/// Computes an aspect-preserving letterboxed rectangle centered inside `container`
/// for a source image of size `src_w × src_h`.
pub fn compute_aspect_fit_rect(container: RectF64, src_w: u32, src_h: u32) -> RectF64 {
    let cw = container.width().max(0.0);
    let ch = container.height().max(0.0);
    if cw <= 0.0 || ch <= 0.0 || src_w == 0 || src_h == 0 {
        return container;
    }
    let sw = src_w as f64;
    let sh = src_h as f64;
    let scale = (cw / sw).min(ch / sh);
    let draw_w = sw * scale;
    let draw_h = sh * scale;
    let left = container.left + (cw - draw_w) * 0.5;
    let top = container.top + (ch - draw_h) * 0.5;
    RectF64::from_xywh(left, top, draw_w, draw_h)
}

/// Snapshot consumed by a [`RenderBackend`] for one frame.
#[derive(Debug, Clone)]
pub struct IslandFrameState {
    pub body_rect: RectF64,
    pub corner_radius: f64,
    pub split_rect: Option<RectF64>,
    pub split_scale: f64,
    pub toolbar: Option<ToolbarRenderState>,
    pub rolling_clock_chars: Vec<RollingChar>,
    pub expanded_clock: Option<ExpandedClockView>,
    pub screenshot_thumbnail: Option<ThumbnailPreview>,
    pub palette: ThemePalette,
    pub activities: ActivitySet,
    pub expanded: bool,
    pub dot_mode: bool,
    pub content_opacity: f64,
    pub dpi_scale: f64,
}

/// Abstract island renderer implemented via DirectComposition on Windows (M1).
pub trait RenderBackend {
    type Error;

    fn render_frame(&mut self, state: &IslandFrameState) -> Result<(), Self::Error>;
    fn resize(
        &mut self,
        width_px: u32,
        height_px: u32,
        effective_dpi: f32,
    ) -> Result<(), Self::Error>;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn aspect_fit_preserves_landscape_portrait_and_square_ratios() {
        let box_rect = RectF64::from_xywh(22.0, 22.0, 140.0, 100.0);

        // Landscape 16:9 -> width-bound (140 x 78.75), centered vertically
        let land = compute_aspect_fit_rect(box_rect, 1600, 900);
        assert!((land.width() - 140.0).abs() < 1e-6);
        assert!((land.height() - 78.75).abs() < 1e-6);
        assert!((land.left - 22.0).abs() < 1e-6);
        assert!((land.center_y() - box_rect.center_y()).abs() < 1e-6);

        // Tall portrait 1:2 -> height-bound (50 x 100), centered horizontally
        let port = compute_aspect_fit_rect(box_rect, 300, 600);
        assert!((port.width() - 50.0).abs() < 1e-6);
        assert!((port.height() - 100.0).abs() < 1e-6);
        assert!((port.top - 22.0).abs() < 1e-6);
        assert!((port.center_x() - box_rect.center_x()).abs() < 1e-6);

        // Zero-dimension fallback returns container safely without NaN
        let zero = compute_aspect_fit_rect(box_rect, 0, 100);
        assert_eq!(zero, box_rect);
    }
}
