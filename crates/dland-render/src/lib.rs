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
    pub bgra: Vec<u8>,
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
