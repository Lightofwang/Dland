//! Direct3D 11 + Direct2D 1.1 + DirectWrite + DirectComposition renderer for DLAND.
//!
//! No Skia or software rasterizer bloat: relies exclusively on Windows inbox
//! graphics DLLs (`d3d11.dll`, `d2d1.dll`, `dwrite.dll`, `dcomp.dll`, `dxgi.dll`).

use dland_core::activity::ActivitySet;
use dland_core::annotation::Rgba;
use dland_core::squircle::RectF64;

#[cfg(windows)]
pub mod d2d_draw;
#[cfg(windows)]
pub mod dcomp_backend;

/// Adaptive dark/light surface palette matching Shima's high-contrast island aesthetic.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ThemePalette {
    pub surface: Rgba,
    pub border: Rgba,
    pub text_primary: Rgba,
    pub text_secondary: Rgba,
    pub text_muted: Rgba,
    pub accent: Rgba,
}

impl ThemePalette {
    pub const DARK: Self = Self {
        surface: Rgba::rgba(0x00, 0x00, 0x00, 0xFA),
        border: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x29),
        text_primary: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xED),
        text_secondary: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xA6),
        text_muted: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x73),
        accent: Rgba::rgb(0x10, 0xAE, 0xFF),
    };

    pub const LIGHT: Self = Self {
        surface: Rgba::rgba(0xF6, 0xF5, 0xF0, 0xF8),
        border: Rgba::rgba(0x14, 0x14, 0x13, 0x1F),
        text_primary: Rgba::rgba(0x14, 0x14, 0x13, 0xEB),
        text_secondary: Rgba::rgba(0x14, 0x14, 0x13, 0xA6),
        text_muted: Rgba::rgba(0x14, 0x14, 0x13, 0x73),
        accent: Rgba::rgb(0x07, 0xC1, 0x60),
    };
}

/// Snapshot consumed by a [`RenderBackend`] for one frame.
#[derive(Debug, Clone)]
pub struct IslandFrameState {
    pub body_rect: RectF64,
    pub corner_radius: f64,
    pub split_circle_scale: f64,
    pub palette: ThemePalette,
    pub activities: ActivitySet,
    pub expanded: bool,
    pub dot_mode: bool,
}

/// Abstract island renderer implemented via DirectComposition on Windows (M1).
pub trait RenderBackend {
    type Error;

    fn render_frame(&mut self, state: &IslandFrameState) -> Result<(), Self::Error>;
    fn resize(&mut self, width_px: u32, height_px: u32, dpi: u32) -> Result<(), Self::Error>;
}
