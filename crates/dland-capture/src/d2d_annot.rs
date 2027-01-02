//! Shared Direct2D 1.1 + DirectWrite annotation renderer used by BOTH the live
//! screenshot overlay (`ID2D1HwndRenderTarget`) and the offscreen WIC exporter
//! (`CreateWicBitmapRenderTarget`) so preview and exported PNG/Clipboard images
//! match pixel-for-pixel (including CJK DirectWrite text and WeChat tapered arrows).

#![cfg_attr(not(windows), allow(dead_code))]

use std::borrow::Cow;

use dland_core::annotation::{
    Annotation, AnnotationKind, AnnotationStyle, ArrowStyle, PointF32, Rgba,
};

#[cfg(windows)]
use std::collections::HashMap;

#[cfg(windows)]
use dland_core::annotation::smooth_polyline;
#[cfg(windows)]
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_RECT_F, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_FIGURE_BEGIN_FILLED,
    D2D1_FIGURE_BEGIN_HOLLOW, D2D1_FIGURE_END_CLOSED, D2D1_FIGURE_END_OPEN, D2D1_PIXEL_FORMAT,
};
#[cfg(windows)]
use windows::Win32::Graphics::Direct2D::{
    D2D1_CAP_STYLE_ROUND, D2D1_DASH_STYLE_DASH, D2D1_ELLIPSE, D2D1_FACTORY_TYPE_SINGLE_THREADED,
    D2D1_LINE_JOIN_ROUND, D2D1_RENDER_TARGET_PROPERTIES, D2D1_RENDER_TARGET_TYPE_SOFTWARE,
    D2D1_ROUNDED_RECT, D2D1_STROKE_STYLE_PROPERTIES, D2D1CreateFactory, ID2D1Factory,
    ID2D1PathGeometry, ID2D1RenderTarget, ID2D1SolidColorBrush, ID2D1StrokeStyle,
};
#[cfg(windows)]
use windows::Win32::Graphics::DirectWrite::{
    DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL,
    DWRITE_FONT_WEIGHT_BOLD, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
    DWRITE_PARAGRAPH_ALIGNMENT_NEAR, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_TEXT_ALIGNMENT_LEADING,
    DWRITE_TEXT_METRICS, DWRITE_WORD_WRAPPING_NO_WRAP, DWriteCreateFactory, IDWriteFactory,
    IDWriteTextFormat, IDWriteTextLayout,
};
#[cfg(windows)]
use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM;
#[cfg(windows)]
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_WICPixelFormat32bppPBGRA, IWICImagingFactory,
    WICBitmapCacheOnLoad, WICBitmapLockWrite, WICRect,
};
#[cfg(windows)]
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
#[cfg(windows)]
use windows::core::w;
#[cfg(windows)]
use windows_numerics::{Matrix3x2, Vector2};

use crate::compositor::apply_mosaic_annotations;
#[cfg(windows)]
use crate::compositor::flatten_annotations_software;
#[cfg(windows)]
use crate::{CaptureError, ComGuard};

/// Cache key for `IDWriteTextFormat` keyed by clamped font size (in tenths of a pt) and boldness.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct TextFormatKey {
    pub font_size_tenths: u16,
    pub bold: bool,
}

impl TextFormatKey {
    pub fn from_style(style: &AnnotationStyle) -> Self {
        let clamped = style.font_size.clamp(12.0, 64.0);
        Self {
            font_size_tenths: (clamped * 10.0).round() as u16,
            bold: style.bold,
        }
    }

    pub fn font_size(self) -> f32 {
        self.font_size_tenths as f32 / 10.0
    }
}

/// Lightweight telemetry counters for verifying cache hits and zero steady-state COM allocations.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct AnnotCacheStats {
    pub stroke_style_creates: u64,
    pub path_geometry_creates: u64,
    pub text_format_creates: u64,
    pub text_layout_creates: u64,
    pub smooth_polyline_calls: u64,
    pub geometry_cache_hits: u64,
    pub text_layout_cache_hits: u64,
    pub live_measure_cache_hits: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct PolylineSignature {
    len: usize,
    first: (u32, u32),
    last: (u32, u32),
    points_hash: u64,
}

impl PolylineSignature {
    pub(crate) fn from_points(pts: &[PointF32]) -> Self {
        let first = pts
            .first()
            .map(|p| (p.x.to_bits(), p.y.to_bits()))
            .unwrap_or((0, 0));
        let last = pts
            .last()
            .map(|p| (p.x.to_bits(), p.y.to_bits()))
            .unwrap_or((0, 0));
        let mut h: u64 = 0xcbf2_9ce4_8422_2325;
        for p in pts {
            h = fnv1a_u32(h, p.x.to_bits());
            h = fnv1a_u32(h, p.y.to_bits());
        }
        Self {
            len: pts.len(),
            first,
            last,
            points_hash: h,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct ArrowSignature {
    start: (u32, u32),
    end: (u32, u32),
    stroke_bits: u32,
    style: u8,
}

impl ArrowSignature {
    pub(crate) fn new(start: PointF32, end: PointF32, stroke: f32, style: ArrowStyle) -> Self {
        let style_tag = match style {
            ArrowStyle::WeChatTapered => 0,
            ArrowStyle::Classic => 1,
            ArrowStyle::Double => 2,
        };
        Self {
            start: (start.x.to_bits(), start.y.to_bits()),
            end: (end.x.to_bits(), end.y.to_bits()),
            stroke_bits: stroke.to_bits(),
            style: style_tag,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct StepTailSignature {
    center: (u32, u32),
    tail: (u32, u32),
}

impl StepTailSignature {
    pub(crate) fn new(center: PointF32, tail: PointF32) -> Self {
        Self {
            center: (center.x.to_bits(), center.y.to_bits()),
            tail: (tail.x.to_bits(), tail.y.to_bits()),
        }
    }
}

#[inline]
fn fnv1a_u32(mut hash: u64, value: u32) -> u64 {
    for b in value.to_le_bytes() {
        hash ^= b as u64;
        hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
    }
    hash
}

/// Start-local polygon geometry for an arrow annotation (coordinates relative to `start`).
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) enum ArrowGeometry {
    /// 7-vertex tapered WeChat arrow body + head.
    WeChatTapered([PointF32; 7]),
    /// Single arrowhead triangle at `end - start` (paired with a shaft line).
    Classic([PointF32; 3]),
    /// Dual arrowhead triangles at `end - start` and `(0, 0)` (paired with a shaft line).
    Double {
        end_head: [PointF32; 3],
        start_head: [PointF32; 3],
    },
}

/// Computes start-local arrow polygon geometry, returning `None` for degenerate arrows (`len <= 2.0`).
pub(crate) fn compute_arrow_geometry(
    start: PointF32,
    end: PointF32,
    stroke: f32,
    style: ArrowStyle,
) -> Option<ArrowGeometry> {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 2.0 {
        return None;
    }

    let ux = dx / len;
    let uy = dy / len;
    let px = -uy;
    let py = ux;
    let head_len = (stroke * 4.5 + 10.0).min(len * 0.45);
    let head_half_w = stroke * 2.4 + 4.5;
    let local_end = PointF32::new(dx, dy);

    match style {
        ArrowStyle::WeChatTapered => {
            // Classic WeChat tapered body widening toward a crisp arrowhead (in start-local coords).
            let tail_hw = (stroke * 0.35).max(1.0);
            let neck_hw = (stroke * 1.15).max(2.6);
            let neck = PointF32::new(
                local_end.x - ux * head_len * 0.85,
                local_end.y - uy * head_len * 0.85,
            );
            let base = PointF32::new(local_end.x - ux * head_len, local_end.y - uy * head_len);
            Some(ArrowGeometry::WeChatTapered([
                PointF32::new(px * tail_hw, py * tail_hw),
                PointF32::new(neck.x + px * neck_hw, neck.y + py * neck_hw),
                PointF32::new(base.x + px * head_half_w, base.y + py * head_half_w),
                local_end,
                PointF32::new(base.x - px * head_half_w, base.y - py * head_half_w),
                PointF32::new(neck.x - px * neck_hw, neck.y - py * neck_hw),
                PointF32::new(-px * tail_hw, -py * tail_hw),
            ]))
        }
        ArrowStyle::Classic => {
            let base = PointF32::new(local_end.x - ux * head_len, local_end.y - uy * head_len);
            Some(ArrowGeometry::Classic([
                local_end,
                PointF32::new(base.x + px * head_half_w, base.y + py * head_half_w),
                PointF32::new(base.x - px * head_half_w, base.y - py * head_half_w),
            ]))
        }
        ArrowStyle::Double => {
            let base = PointF32::new(local_end.x - ux * head_len, local_end.y - uy * head_len);
            let end_head = [
                local_end,
                PointF32::new(base.x + px * head_half_w, base.y + py * head_half_w),
                PointF32::new(base.x - px * head_half_w, base.y - py * head_half_w),
            ];
            let s_base = PointF32::new(ux * head_len, uy * head_len);
            let start_head = [
                PointF32::new(0.0, 0.0),
                PointF32::new(s_base.x + px * head_half_w, s_base.y + py * head_half_w),
                PointF32::new(s_base.x - px * head_half_w, s_base.y - py * head_half_w),
            ];
            Some(ArrowGeometry::Double {
                end_head,
                start_head,
            })
        }
    }
}

/// Computes center-local step-badge pointer tail triangle vertices, returning `None`
/// when the pointer distance is `<= 12.0`.
pub(crate) fn compute_step_tail_triangle(
    center: PointF32,
    tail: PointF32,
) -> Option<[PointF32; 3]> {
    let dx = tail.x - center.x;
    let dy = tail.y - center.y;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 12.0 {
        return None;
    }
    let px = -dy / len;
    let py = dx / len;
    Some([
        PointF32::new(dx, dy),
        PointF32::new(px * 5.5, py * 5.5),
        PointF32::new(-px * 5.5, -py * 5.5),
    ])
}

/// Computes integer ITU-R BT.601 luminance `(r * 299 + g * 587 + b * 114) / 1000`.
#[inline]
pub(crate) fn bt601_luma(color: Rgba) -> u32 {
    (color.r as u32 * 299 + color.g as u32 * 587 + color.b as u32 * 114) / 1000
}

/// Selects high-contrast step-badge text color based on BT.601 luminance threshold (`> 175`).
#[inline]
pub(crate) fn step_badge_text_color(bg: Rgba) -> Rgba {
    if bt601_luma(bg) > 175 {
        Rgba::rgb(24, 24, 24)
    } else {
        Rgba::rgb(255, 255, 255)
    }
}

/// Estimates fallback text block dimensions `(width, height)` when DirectWrite layout
/// creation is unavailable.
pub(crate) fn estimate_text_block_fallback(content: &str, font_size: f32) -> (f32, f32) {
    let clamped = font_size.clamp(12.0, 64.0);
    let sample = if content.is_empty() { " " } else { content };
    let lines = sample.split('\n').count().max(1) as f32;
    (
        sample.chars().count().max(1) as f32 * clamped * 0.65,
        lines * clamped * 1.35,
    )
}

/// Platform-independent rounded background pill geometry for text annotations.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct TextPillRect {
    pub left: f32,
    pub top: f32,
    pub right: f32,
    pub bottom: f32,
    pub radius_x: f32,
    pub radius_y: f32,
}

/// Computes the padded rounded background pill rectangle around a text block.
pub(crate) fn compute_text_pill_rect(pos: PointF32, text_size: (f32, f32)) -> TextPillRect {
    const PAD_X: f32 = 8.0;
    const PAD_Y: f32 = 4.0;
    const RADIUS: f32 = 6.0;
    TextPillRect {
        left: pos.x - PAD_X,
        top: pos.y - PAD_Y,
        right: pos.x + text_size.0 + PAD_X,
        bottom: pos.y + text_size.1 + PAD_Y,
        radius_x: RADIUS,
        radius_y: RADIUS,
    }
}

/// Composes a local translation `T(tx, ty)` before an existing row-major 3x2 affine transform `prev`
/// (`p' = (p * T(tx, ty)) * prev`).
#[inline]
pub(crate) fn compose_translation_2d(prev: [f32; 6], tx: f32, ty: f32) -> [f32; 6] {
    [
        prev[0],
        prev[1],
        prev[2],
        prev[3],
        tx * prev[0] + ty * prev[2] + prev[4],
        tx * prev[1] + ty * prev[3] + prev[5],
    ]
}

/// Bounded cache for live IME text measurements (e.g. `committed_prefix` and `active_line_text`)
/// so cursor blinking, mouse movement, and `update_ime_anchor` avoid repeated DirectWrite layouts.
#[derive(Debug, Default)]
pub(crate) struct LiveTextMetricCache {
    entries: Vec<(TextFormatKey, String, (f32, f32))>,
}

impl LiveTextMetricCache {
    const MAX_ENTRIES: usize = 4;

    pub(crate) fn get(&self, key: TextFormatKey, text: &str) -> Option<(f32, f32)> {
        self.entries
            .iter()
            .find(|(k, s, _)| *k == key && s == text)
            .map(|(_, _, dims)| *dims)
    }

    pub(crate) fn insert(&mut self, key: TextFormatKey, text: &str, dims: (f32, f32)) {
        if let Some(existing) = self
            .entries
            .iter_mut()
            .find(|(k, s, _)| *k == key && s == text)
        {
            existing.2 = dims;
            return;
        }
        if self.entries.len() >= Self::MAX_ENTRIES {
            self.entries.remove(0);
        }
        self.entries.push((key, text.to_string(), dims));
    }

    pub(crate) fn clear(&mut self) {
        self.entries.clear();
    }

    #[cfg(test)]
    pub(crate) fn len(&self) -> usize {
        self.entries.len()
    }
}

#[cfg(windows)]
enum CachedAnnotEntry {
    Freehand {
        sig: PolylineSignature,
        anchor: PointF32,
        single_point: Option<PointF32>,
        geometry: Option<ID2D1PathGeometry>,
    },
    Highlighter {
        sig: PolylineSignature,
        anchor: PointF32,
        single_point: Option<PointF32>,
        geometry: Option<ID2D1PathGeometry>,
    },
    Arrow {
        sig: ArrowSignature,
        anchor: PointF32,
        geometry: ID2D1PathGeometry,
    },
    StepTail {
        sig: StepTailSignature,
        anchor: PointF32,
        geometry: ID2D1PathGeometry,
    },
    Text {
        format_key: TextFormatKey,
        content: String,
        layout: IDWriteTextLayout,
        size: (f32, f32),
    },
}

#[cfg(windows)]
struct CachedLiveTextLayout {
    format_key: TextFormatKey,
    content: String,
    layout: IDWriteTextLayout,
    size: (f32, f32),
}

/// Session- or export-scoped cache of factory-level Direct2D stroke styles, DirectWrite text
/// formats, and per-annotation local-coordinate path geometries / text layouts.
///
/// Factory-level resources (`ID2D1StrokeStyle`, `ID2D1PathGeometry`, `IDWriteTextFormat`,
/// `IDWriteTextLayout`) are device-independent and survive `D2DERR_RECREATE_TARGET` when only
/// the render target is recreated; call [`AnnotRenderCache::clear`] or [`AnnotRenderCache::reset`]
/// if the underlying `ID2D1Factory` or `IDWriteFactory` is recreated.
#[cfg(windows)]
pub struct AnnotRenderCache {
    round_solid_stroke: Option<ID2D1StrokeStyle>,
    round_dashed_stroke: Option<ID2D1StrokeStyle>,
    step_badge_format: Option<IDWriteTextFormat>,
    text_formats: HashMap<TextFormatKey, IDWriteTextFormat>,
    entries: HashMap<u64, CachedAnnotEntry>,
    live_text_layout: Option<CachedLiveTextLayout>,
    live_metrics: LiveTextMetricCache,
    stats: AnnotCacheStats,
}

#[cfg(windows)]
impl AnnotRenderCache {
    pub fn new(factory: &ID2D1Factory, dwrite: &IDWriteFactory) -> Self {
        let mut stats = AnnotCacheStats::default();
        let round_solid_stroke = create_round_stroke(factory, false);
        if round_solid_stroke.is_some() {
            stats.stroke_style_creates += 1;
        }
        let round_dashed_stroke = create_round_stroke(factory, true);
        if round_dashed_stroke.is_some() {
            stats.stroke_style_creates += 1;
        }
        let step_badge_format = create_step_badge_text_format(dwrite);
        if step_badge_format.is_some() {
            stats.text_format_creates += 1;
        }
        Self {
            round_solid_stroke,
            round_dashed_stroke,
            step_badge_format,
            text_formats: HashMap::new(),
            entries: HashMap::new(),
            live_text_layout: None,
            live_metrics: LiveTextMetricCache::default(),
            stats,
        }
    }

    pub fn stats(&self) -> AnnotCacheStats {
        self.stats
    }

    pub fn reset_stats(&mut self) {
        self.stats = AnnotCacheStats::default();
    }

    pub fn cached_annotation_count(&self) -> usize {
        self.entries.len()
    }

    pub fn solid_stroke(&self) -> Option<&ID2D1StrokeStyle> {
        self.round_solid_stroke.as_ref()
    }

    pub fn dashed_stroke(&self) -> Option<&ID2D1StrokeStyle> {
        self.round_dashed_stroke.as_ref()
    }

    pub fn stroke_style(&self, dashed: bool) -> Option<&ID2D1StrokeStyle> {
        if dashed {
            self.round_dashed_stroke.as_ref()
        } else {
            self.round_solid_stroke.as_ref()
        }
    }

    pub fn step_badge_format(&self) -> Option<&IDWriteTextFormat> {
        self.step_badge_format.as_ref()
    }

    /// Removes cached entries for annotations that are no longer in `items` (e.g. deleted or undone).
    pub fn prune_stale(&mut self, items: &[Annotation]) {
        if self.entries.is_empty() {
            return;
        }
        self.entries
            .retain(|id, _| items.iter().any(|item| item.id == *id));
    }

    /// Invalidates any cached geometry or text layout for a specific annotation `id`.
    pub fn invalidate(&mut self, id: u64) {
        self.entries.remove(&id);
    }

    /// Releases transient live IME text layout and measurement cache entries.
    pub fn clear_live_text_cache(&mut self) {
        self.live_text_layout = None;
        self.live_metrics.clear();
    }

    /// Clears all cached resources (call if `ID2D1Factory` or `IDWriteFactory` is discarded).
    pub fn clear(&mut self) {
        self.round_solid_stroke = None;
        self.round_dashed_stroke = None;
        self.step_badge_format = None;
        self.text_formats.clear();
        self.entries.clear();
        self.live_text_layout = None;
        self.live_metrics.clear();
    }

    /// Rebuilds factory-level cached resources against a new `ID2D1Factory` / `IDWriteFactory`.
    pub fn reset(&mut self, factory: &ID2D1Factory, dwrite: &IDWriteFactory) {
        *self = Self::new(factory, dwrite);
    }

    fn get_or_create_text_format(
        &mut self,
        dwrite: &IDWriteFactory,
        style: &AnnotationStyle,
    ) -> Option<IDWriteTextFormat> {
        let key = TextFormatKey::from_style(style);
        if let Some(fmt) = self.text_formats.get(&key) {
            return Some(fmt.clone());
        }
        let fmt = create_annotation_text_format(dwrite, style).ok()?;
        self.stats.text_format_creates += 1;
        self.text_formats.insert(key, fmt.clone());
        Some(fmt)
    }

    fn build_text_layout(
        &mut self,
        dwrite: &IDWriteFactory,
        content: &str,
        style: &AnnotationStyle,
    ) -> Option<(IDWriteTextLayout, (f32, f32))> {
        let font_size = style.font_size.clamp(12.0, 64.0);
        let fmt = self.get_or_create_text_format(dwrite, style)?;
        let wide: Vec<u16> = content.encode_utf16().collect();
        let layout = unsafe { dwrite.CreateTextLayout(&wide, &fmt, 2048.0, 2048.0) }.ok()?;
        self.stats.text_layout_creates += 1;
        let mut metrics = DWRITE_TEXT_METRICS::default();
        let size = if unsafe { layout.GetMetrics(&mut metrics) }.is_ok() {
            (
                metrics.widthIncludingTrailingWhitespace.max(4.0),
                metrics.height.max(font_size * 1.3),
            )
        } else {
            (font_size, font_size * 1.35)
        };
        Some((layout, size))
    }

    fn get_or_create_annot_text_layout(
        &mut self,
        dwrite: &IDWriteFactory,
        id: u64,
        content: &str,
        style: &AnnotationStyle,
        cache_geometry: bool,
    ) -> Option<(IDWriteTextLayout, (f32, f32))> {
        let key = TextFormatKey::from_style(style);
        if cache_geometry
            && let Some(CachedAnnotEntry::Text {
                format_key,
                content: cached_content,
                layout,
                size,
            }) = self.entries.get(&id)
            && *format_key == key
            && cached_content == content
        {
            self.stats.text_layout_cache_hits += 1;
            return Some((layout.clone(), *size));
        }

        let (layout, size) = self.build_text_layout(dwrite, content, style)?;
        if cache_geometry {
            self.entries.insert(
                id,
                CachedAnnotEntry::Text {
                    format_key: key,
                    content: content.to_string(),
                    layout: layout.clone(),
                    size,
                },
            );
        }
        Some((layout, size))
    }

    fn get_or_create_live_text_layout(
        &mut self,
        dwrite: &IDWriteFactory,
        content: &str,
        style: &AnnotationStyle,
    ) -> Option<(IDWriteTextLayout, (f32, f32))> {
        let key = TextFormatKey::from_style(style);
        if let Some(cached) = &self.live_text_layout
            && cached.format_key == key
            && cached.content == content
        {
            self.stats.text_layout_cache_hits += 1;
            return Some((cached.layout.clone(), cached.size));
        }
        let (layout, size) = self.build_text_layout(dwrite, content, style)?;
        self.live_text_layout = Some(CachedLiveTextLayout {
            format_key: key,
            content: content.to_string(),
            layout: layout.clone(),
            size,
        });
        Some((layout, size))
    }
}

#[cfg(windows)]
pub fn to_color_f(c: Rgba, alpha_mul: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: c.r as f32 / 255.0,
        g: c.g as f32 / 255.0,
        b: c.b as f32 / 255.0,
        a: (c.a as f32 / 255.0) * alpha_mul.clamp(0.0, 1.0),
    }
}

#[cfg(windows)]
pub fn create_round_stroke(factory: &ID2D1Factory, dashed: bool) -> Option<ID2D1StrokeStyle> {
    let props = D2D1_STROKE_STYLE_PROPERTIES {
        startCap: D2D1_CAP_STYLE_ROUND,
        endCap: D2D1_CAP_STYLE_ROUND,
        dashCap: D2D1_CAP_STYLE_ROUND,
        lineJoin: D2D1_LINE_JOIN_ROUND,
        miterLimit: 4.0,
        dashStyle: if dashed {
            D2D1_DASH_STYLE_DASH
        } else {
            Default::default()
        },
        dashOffset: 0.0,
    };
    unsafe { factory.CreateStrokeStyle(&props, None) }.ok()
}

#[cfg(windows)]
fn create_step_badge_text_format(dwrite: &IDWriteFactory) -> Option<IDWriteTextFormat> {
    let fmt = unsafe {
        dwrite.CreateTextFormat(
            w!("Segoe UI"),
            None,
            DWRITE_FONT_WEIGHT_BOLD,
            DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL,
            13.0,
            w!("en-US"),
        )
    }
    .ok()?;
    unsafe {
        let _ = fmt.SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
        let _ = fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        let _ = fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
    }
    Some(fmt)
}

#[cfg(windows)]
fn draw_with_translation(rt: &ID2D1RenderTarget, tx: f32, ty: f32, draw_fn: impl FnOnce()) {
    let mut prev = Matrix3x2::default();
    unsafe { rt.GetTransform(&mut prev) };
    let [m11, m12, m21, m22, m31, m32] = compose_translation_2d(
        [prev.M11, prev.M12, prev.M21, prev.M22, prev.M31, prev.M32],
        tx,
        ty,
    );
    let translated = Matrix3x2 {
        M11: m11,
        M12: m12,
        M21: m21,
        M22: m22,
        M31: m31,
        M32: m32,
    };
    unsafe { rt.SetTransform(&translated) };
    draw_fn();
    unsafe { rt.SetTransform(&prev) };
}

/// Draws a single vector/text annotation on `rt` shifting coordinates by `-origin`.
/// Mosaic annotations are pre-baked into the base bitmap before calling this function.
///
/// Pass `cache_geometry = true` for committed document annotations so path geometries, smoothed
/// polylines, and text layouts are reused across frames; pass `cache_geometry = false` for
/// transient dragging previews so they reuse factory strokes/formats without polluting the cache.
#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
pub fn draw_annotation(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    dwrite: &IDWriteFactory,
    brush: &ID2D1SolidColorBrush,
    cache: &mut AnnotRenderCache,
    origin: (f32, f32),
    item: &Annotation,
    selected: bool,
    cache_geometry: bool,
) {
    let ox = origin.0;
    let oy = origin.1;
    let style = &item.style;
    let stroke = style.stroke_width.clamp(1.0, 32.0);
    let stroke_style = cache.stroke_style(style.dashed).cloned();

    match &item.kind {
        AnnotationKind::Mosaic { .. } => {}
        AnnotationKind::Rect { rect } => {
            let r = D2D_RECT_F {
                left: rect.x as f32 - ox,
                top: rect.y as f32 - oy,
                right: rect.right() as f32 - ox,
                bottom: rect.bottom() as f32 - oy,
            };
            unsafe {
                brush.SetColor(&to_color_f(style.color, 1.0));
                if style.corner_radius > 0.5 {
                    let rr = D2D1_ROUNDED_RECT {
                        rect: r,
                        radiusX: style.corner_radius,
                        radiusY: style.corner_radius,
                    };
                    if style.filled {
                        rt.FillRoundedRectangle(&rr, brush);
                    } else {
                        rt.DrawRoundedRectangle(&rr, brush, stroke, stroke_style.as_ref());
                    }
                } else if style.filled {
                    rt.FillRectangle(&r, brush);
                } else {
                    rt.DrawRectangle(&r, brush, stroke, stroke_style.as_ref());
                }
            }
        }
        AnnotationKind::Ellipse { rect } => {
            let rx = rect.width as f32 * 0.5;
            let ry = rect.height as f32 * 0.5;
            let ell = D2D1_ELLIPSE {
                point: Vector2 {
                    X: rect.x as f32 - ox + rx,
                    Y: rect.y as f32 - oy + ry,
                },
                radiusX: rx.max(0.5),
                radiusY: ry.max(0.5),
            };
            unsafe {
                brush.SetColor(&to_color_f(style.color, 1.0));
                if style.filled {
                    rt.FillEllipse(&ell, brush);
                } else {
                    rt.DrawEllipse(&ell, brush, stroke, stroke_style.as_ref());
                }
            }
        }
        AnnotationKind::Line { start, end } => unsafe {
            brush.SetColor(&to_color_f(style.color, 1.0));
            rt.DrawLine(
                Vector2 {
                    X: start.x - ox,
                    Y: start.y - oy,
                },
                Vector2 {
                    X: end.x - ox,
                    Y: end.y - oy,
                },
                brush,
                stroke,
                stroke_style.as_ref(),
            );
        },
        AnnotationKind::Arrow {
            start,
            end,
            style: arrow_style,
        } => {
            draw_arrow(
                rt,
                factory,
                brush,
                cache,
                item.id,
                *start,
                *end,
                origin,
                stroke,
                *arrow_style,
                style.color,
                cache_geometry,
            );
        }
        AnnotationKind::Freehand(pts) => {
            draw_cached_polyline(
                rt,
                factory,
                brush,
                cache,
                item.id,
                pts,
                origin,
                stroke,
                style.color,
                1.0,
                true,
                cache_geometry,
            );
        }
        AnnotationKind::Highlighter(pts) => {
            draw_cached_polyline(
                rt,
                factory,
                brush,
                cache,
                item.id,
                pts,
                origin,
                (stroke * 4.5).max(16.0),
                style.color,
                0.38,
                false,
                cache_geometry,
            );
        }
        AnnotationKind::Text { pos, content } => {
            if !content.is_empty()
                && let Some((layout, (tw, th))) = cache.get_or_create_annot_text_layout(
                    dwrite,
                    item.id,
                    content,
                    style,
                    cache_geometry,
                )
            {
                draw_text_layout_with_style(
                    rt,
                    brush,
                    &layout,
                    PointF32::new(pos.x - ox, pos.y - oy),
                    (tw, th),
                    style,
                );
            }
        }
        AnnotationKind::StepBadge {
            center,
            number,
            tail,
        } => {
            let cx = center.x - ox;
            let cy = center.y - oy;
            let r = 13.0f32;
            if let Some(t) = tail {
                draw_step_tail(
                    rt,
                    factory,
                    brush,
                    cache,
                    item.id,
                    *center,
                    *t,
                    origin,
                    style.color,
                    cache_geometry,
                );
            } else if cache_geometry {
                cache.invalidate(item.id);
            }
            let ell = D2D1_ELLIPSE {
                point: Vector2 { X: cx, Y: cy },
                radiusX: r,
                radiusY: r,
            };
            unsafe {
                brush.SetColor(&to_color_f(style.color, 1.0));
                rt.FillEllipse(&ell, brush);
                brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.92));
                rt.DrawEllipse(&ell, brush, 1.5, None);
            }
            if let Some(fmt) = cache.step_badge_format() {
                let text = number.to_string();
                let wide: Vec<u16> = text.encode_utf16().collect();
                let rect = D2D_RECT_F {
                    left: cx - r,
                    top: cy - r,
                    right: cx + r,
                    bottom: cy + r,
                };
                let text_col = step_badge_text_color(style.color);
                unsafe {
                    brush.SetColor(&to_color_f(text_col, 1.0));
                    rt.DrawText(
                        &wide,
                        fmt,
                        &rect,
                        brush,
                        Default::default(),
                        Default::default(),
                    );
                }
            }
        }
    }

    if selected {
        draw_annotation_selection_chrome(rt, brush, cache, origin, item);
    }
}

/// Draws the dashed selection outline and interactive resize/endpoint handles for a selected
/// annotation on the live overlay (never invoked during offscreen export).
#[cfg(windows)]
pub fn draw_annotation_selection_chrome(
    rt: &ID2D1RenderTarget,
    brush: &ID2D1SolidColorBrush,
    cache: &mut AnnotRenderCache,
    origin: (f32, f32),
    item: &Annotation,
) {
    let ox = origin.0;
    let oy = origin.1;
    let accent = Rgba::rgb(0x10, 0xAE, 0xFF);
    let bb = item.bounding_box().inflate(4);
    let sel_rect = D2D_RECT_F {
        left: bb.x as f32 - ox,
        top: bb.y as f32 - oy,
        right: bb.right() as f32 - ox,
        bottom: bb.bottom() as f32 - oy,
    };
    let dash = cache.dashed_stroke();
    unsafe {
        brush.SetColor(&to_color_f(accent, 0.95));
        rt.DrawRectangle(&sel_rect, brush, 1.25, dash);
    }

    for (_, pos) in item.handles() {
        let hx = pos.x - ox;
        let hy = pos.y - oy;
        let hr = D2D_RECT_F {
            left: hx - 4.0,
            top: hy - 4.0,
            right: hx + 4.0,
            bottom: hy + 4.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 1.0));
            rt.FillRectangle(&hr, brush);
            brush.SetColor(&to_color_f(accent, 1.0));
            rt.DrawRectangle(&hr, brush, 1.5, None);
        }
    }
}

/// Measures text width/height in pixels for live text caret & IME candidate anchoring,
/// reusing cached `IDWriteTextFormat` and recent live measurement entries.
#[cfg(windows)]
pub fn measure_text_block(
    dwrite: &IDWriteFactory,
    cache: &mut AnnotRenderCache,
    content: &str,
    style: &AnnotationStyle,
) -> (f32, f32) {
    let sample = if content.is_empty() { " " } else { content };
    let key = TextFormatKey::from_style(style);
    if let Some(dims) = cache.live_metrics.get(key, sample) {
        cache.stats.live_measure_cache_hits += 1;
        return dims;
    }
    let Some((_, dims)) = cache.build_text_layout(dwrite, sample, style) else {
        return estimate_text_block_fallback(sample, style.font_size);
    };
    cache.live_metrics.insert(key, sample, dims);
    dims
}

#[cfg(windows)]
pub fn create_annotation_text_format(
    dwrite: &IDWriteFactory,
    style: &AnnotationStyle,
) -> windows::core::Result<IDWriteTextFormat> {
    let weight = if style.bold {
        DWRITE_FONT_WEIGHT_BOLD
    } else {
        DWRITE_FONT_WEIGHT_SEMI_BOLD
    };
    let fmt = unsafe {
        dwrite.CreateTextFormat(
            w!("Microsoft YaHei UI"),
            None,
            weight,
            DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL,
            style.font_size.clamp(12.0, 64.0),
            w!("zh-CN"),
        )
    }?;
    unsafe {
        let _ = fmt.SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
        let _ = fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
    }
    Ok(fmt)
}

#[cfg(windows)]
pub fn draw_text_annotation(
    rt: &ID2D1RenderTarget,
    dwrite: &IDWriteFactory,
    brush: &ID2D1SolidColorBrush,
    cache: &mut AnnotRenderCache,
    pos: PointF32,
    content: &str,
    style: &AnnotationStyle,
) {
    if content.is_empty() {
        return;
    }
    let Some((layout, size)) = cache.get_or_create_live_text_layout(dwrite, content, style) else {
        return;
    };
    draw_text_layout_with_style(rt, brush, &layout, pos, size, style);
}

#[cfg(windows)]
fn draw_text_layout_with_style(
    rt: &ID2D1RenderTarget,
    brush: &ID2D1SolidColorBrush,
    layout: &IDWriteTextLayout,
    pos: PointF32,
    (tw, th): (f32, f32),
    style: &AnnotationStyle,
) {
    if style.text_bg_pill {
        let pill = compute_text_pill_rect(pos, (tw, th));
        let rr = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: pill.left,
                top: pill.top,
                right: pill.right,
                bottom: pill.bottom,
            },
            radiusX: pill.radius_x,
            radiusY: pill.radius_y,
        };
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0x14, 0x14, 0x16, 0xCC), 1.0));
            rt.FillRoundedRectangle(&rr, brush);
        }
    }
    unsafe {
        // Subtle 1px drop shadow improves readability on bright & busy backgrounds.
        if !style.text_bg_pill {
            brush.SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 140), 1.0));
            rt.DrawTextLayout(
                Vector2 {
                    X: pos.x + 1.0,
                    Y: pos.y + 1.0,
                },
                layout,
                brush,
                Default::default(),
            );
        }
        brush.SetColor(&to_color_f(style.color, 1.0));
        rt.DrawTextLayout(
            Vector2 { X: pos.x, Y: pos.y },
            layout,
            brush,
            Default::default(),
        );
    }
}

#[cfg(windows)]
fn build_local_polyline_geometry(
    factory: &ID2D1Factory,
    pts: &[PointF32],
    anchor: PointF32,
) -> Option<ID2D1PathGeometry> {
    if pts.len() < 2 {
        return None;
    }
    let geom = unsafe { factory.CreatePathGeometry() }.ok()?;
    let sink = unsafe { geom.Open() }.ok()?;
    unsafe {
        sink.BeginFigure(
            Vector2 {
                X: pts[0].x - anchor.x,
                Y: pts[0].y - anchor.y,
            },
            D2D1_FIGURE_BEGIN_HOLLOW,
        );
        for p in &pts[1..] {
            sink.AddLine(Vector2 {
                X: p.x - anchor.x,
                Y: p.y - anchor.y,
            });
        }
        sink.EndFigure(D2D1_FIGURE_END_OPEN);
        sink.Close().ok()?;
    }
    Some(geom)
}

#[cfg(windows)]
fn build_local_polygon_geometry(
    factory: &ID2D1Factory,
    polygons: &[&[PointF32]],
) -> Option<ID2D1PathGeometry> {
    let geom = unsafe { factory.CreatePathGeometry() }.ok()?;
    let sink = unsafe { geom.Open() }.ok()?;
    let mut added = false;
    unsafe {
        for pts in polygons {
            if pts.len() < 3 {
                continue;
            }
            sink.BeginFigure(
                Vector2 {
                    X: pts[0].x,
                    Y: pts[0].y,
                },
                D2D1_FIGURE_BEGIN_FILLED,
            );
            for p in &pts[1..] {
                sink.AddLine(Vector2 { X: p.x, Y: p.y });
            }
            sink.EndFigure(D2D1_FIGURE_END_CLOSED);
            added = true;
        }
        if !added {
            let _ = sink.Close();
            return None;
        }
        sink.Close().ok()?;
    }
    Some(geom)
}

#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
fn draw_cached_polyline(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    cache: &mut AnnotRenderCache,
    id: u64,
    pts: &[PointF32],
    origin: (f32, f32),
    stroke: f32,
    color: Rgba,
    alpha: f32,
    smooth: bool,
    cache_geometry: bool,
) {
    if pts.is_empty() {
        return;
    }
    let sig = PolylineSignature::from_points(pts);
    if cache_geometry {
        let hit = match cache.entries.get(&id) {
            Some(CachedAnnotEntry::Freehand {
                sig: cached_sig,
                anchor,
                single_point,
                geometry,
            }) if smooth && *cached_sig == sig => Some((*anchor, *single_point, geometry.clone())),
            Some(CachedAnnotEntry::Highlighter {
                sig: cached_sig,
                anchor,
                single_point,
                geometry,
            }) if !smooth && *cached_sig == sig => Some((*anchor, *single_point, geometry.clone())),
            _ => None,
        };
        if let Some((anchor, single_point, geometry)) = hit {
            cache.stats.geometry_cache_hits += 1;
            render_polyline_geom(
                rt,
                brush,
                cache.solid_stroke(),
                origin,
                anchor,
                single_point,
                geometry.as_ref(),
                stroke,
                color,
                alpha,
            );
            return;
        }
    }

    let smoothed_owned;
    let effective_pts: &[PointF32] = if smooth {
        cache.stats.smooth_polyline_calls += 1;
        smoothed_owned = smooth_polyline(pts, 1.2);
        &smoothed_owned
    } else {
        pts
    };

    if effective_pts.is_empty() {
        return;
    }
    let anchor = effective_pts[0];
    let (single_point, geometry) = if effective_pts.len() == 1 {
        (Some(effective_pts[0]), None)
    } else {
        let geom = build_local_polyline_geometry(factory, effective_pts, anchor);
        if geom.is_some() {
            cache.stats.path_geometry_creates += 1;
        }
        (None, geom)
    };

    render_polyline_geom(
        rt,
        brush,
        cache.solid_stroke(),
        origin,
        anchor,
        single_point,
        geometry.as_ref(),
        stroke,
        color,
        alpha,
    );

    if cache_geometry {
        let entry = if smooth {
            CachedAnnotEntry::Freehand {
                sig,
                anchor,
                single_point,
                geometry,
            }
        } else {
            CachedAnnotEntry::Highlighter {
                sig,
                anchor,
                single_point,
                geometry,
            }
        };
        cache.entries.insert(id, entry);
    }
}

#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
fn render_polyline_geom(
    rt: &ID2D1RenderTarget,
    brush: &ID2D1SolidColorBrush,
    solid_stroke: Option<&ID2D1StrokeStyle>,
    origin: (f32, f32),
    anchor: PointF32,
    single_point: Option<PointF32>,
    geometry: Option<&ID2D1PathGeometry>,
    stroke: f32,
    color: Rgba,
    alpha: f32,
) {
    if let Some(pt) = single_point {
        let ell = D2D1_ELLIPSE {
            point: Vector2 {
                X: pt.x - origin.0,
                Y: pt.y - origin.1,
            },
            radiusX: stroke * 0.5,
            radiusY: stroke * 0.5,
        };
        unsafe {
            brush.SetColor(&to_color_f(color, alpha));
            rt.FillEllipse(&ell, brush);
        }
        return;
    }
    if let Some(geom) = geometry {
        draw_with_translation(rt, anchor.x - origin.0, anchor.y - origin.1, || unsafe {
            brush.SetColor(&to_color_f(color, alpha));
            rt.DrawGeometry(geom, brush, stroke, solid_stroke);
        });
    }
}

#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
fn draw_arrow(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    cache: &mut AnnotRenderCache,
    id: u64,
    start: PointF32,
    end: PointF32,
    origin: (f32, f32),
    stroke: f32,
    style: ArrowStyle,
    color: Rgba,
    cache_geometry: bool,
) {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 2.0 {
        return;
    }

    if matches!(style, ArrowStyle::Classic | ArrowStyle::Double) {
        let ss = cache.solid_stroke();
        unsafe {
            brush.SetColor(&to_color_f(color, 1.0));
            rt.DrawLine(
                Vector2 {
                    X: start.x - origin.0,
                    Y: start.y - origin.1,
                },
                Vector2 {
                    X: end.x - origin.0,
                    Y: end.y - origin.1,
                },
                brush,
                stroke,
                ss,
            );
        }
    }

    let sig = ArrowSignature::new(start, end, stroke, style);
    if cache_geometry
        && let Some(CachedAnnotEntry::Arrow {
            sig: cached_sig,
            anchor,
            geometry,
        }) = cache.entries.get(&id)
        && *cached_sig == sig
    {
        let anchor = *anchor;
        let geom = geometry.clone();
        cache.stats.geometry_cache_hits += 1;
        draw_with_translation(rt, anchor.x - origin.0, anchor.y - origin.1, || unsafe {
            brush.SetColor(&to_color_f(color, 1.0));
            rt.FillGeometry(&geom, brush, None);
        });
        return;
    }

    let Some(arrow_geom) = compute_arrow_geometry(start, end, stroke, style) else {
        return;
    };
    let geom = match &arrow_geom {
        ArrowGeometry::WeChatTapered(pts) => build_local_polygon_geometry(factory, &[pts]),
        ArrowGeometry::Classic(tri) => build_local_polygon_geometry(factory, &[tri]),
        ArrowGeometry::Double {
            end_head,
            start_head,
        } => build_local_polygon_geometry(factory, &[end_head, start_head]),
    };

    let Some(geom) = geom else {
        return;
    };
    cache.stats.path_geometry_creates += 1;

    draw_with_translation(rt, start.x - origin.0, start.y - origin.1, || unsafe {
        brush.SetColor(&to_color_f(color, 1.0));
        rt.FillGeometry(&geom, brush, None);
    });

    if cache_geometry {
        cache.entries.insert(
            id,
            CachedAnnotEntry::Arrow {
                sig,
                anchor: start,
                geometry: geom,
            },
        );
    }
}

#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
fn draw_step_tail(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    cache: &mut AnnotRenderCache,
    id: u64,
    center: PointF32,
    tail: PointF32,
    origin: (f32, f32),
    color: Rgba,
    cache_geometry: bool,
) {
    let Some(tri) = compute_step_tail_triangle(center, tail) else {
        if cache_geometry {
            cache.invalidate(id);
        }
        return;
    };

    let sig = StepTailSignature::new(center, tail);
    if cache_geometry
        && let Some(CachedAnnotEntry::StepTail {
            sig: cached_sig,
            anchor,
            geometry,
        }) = cache.entries.get(&id)
        && *cached_sig == sig
    {
        let anchor = *anchor;
        let geom = geometry.clone();
        cache.stats.geometry_cache_hits += 1;
        draw_with_translation(rt, anchor.x - origin.0, anchor.y - origin.1, || unsafe {
            brush.SetColor(&to_color_f(color, 1.0));
            rt.FillGeometry(&geom, brush, None);
        });
        return;
    }

    let Some(geom) = build_local_polygon_geometry(factory, &[&tri]) else {
        return;
    };
    cache.stats.path_geometry_creates += 1;

    draw_with_translation(rt, center.x - origin.0, center.y - origin.1, || unsafe {
        brush.SetColor(&to_color_f(color, 1.0));
        rt.FillGeometry(&geom, brush, None);
    });

    if cache_geometry {
        cache.entries.insert(
            id,
            CachedAnnotEntry::StepTail {
                sig,
                anchor: center,
                geometry: geom,
            },
        );
    }
}

/// Prepares the base BGRA slice for vector annotation flattening:
/// - Returns `None` if `width * height * 4` is zero, overflows, or exceeds `base_bgra.len()`.
/// - Returns `Some(Cow::Borrowed(&base_bgra[..expected]))` when `items` contains no
///   `AnnotationKind::Mosaic`, avoiding a full-frame BGRA clone.
/// - Returns `Some(Cow::Owned(mosaiced))` when at least one mosaic annotation is present.
pub(crate) fn prepare_mosaic_base_bgra<'a>(
    base_bgra: &'a [u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Option<Cow<'a, [u8]>> {
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .unwrap_or(0);
    if expected == 0 || base_bgra.len() < expected {
        return None;
    }
    let has_mosaic = items
        .iter()
        .any(|item| matches!(item.kind, AnnotationKind::Mosaic { .. }));
    if !has_mosaic {
        return Some(Cow::Borrowed(&base_bgra[..expected]));
    }
    let mosaiced = apply_mosaic_annotations(base_bgra, width, height, origin, items);
    if mosaiced.is_empty() {
        None
    } else {
        Some(Cow::Owned(mosaiced))
    }
}

/// Flattens mosaic + all vector & DirectWrite CJK text annotations onto a cropped BGRA8 buffer
/// reusing caller-owned session-level WIC, Direct2D, DirectWrite factories and `AnnotRenderCache`
/// (falling back to software rasterizer on error).
#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
pub fn flatten_annotations_d2d_wic_with_context(
    wic: &IWICImagingFactory,
    d2d_factory: &ID2D1Factory,
    dwrite: &IDWriteFactory,
    cache: &mut AnnotRenderCache,
    base_bgra: &[u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Vec<u8> {
    if items.is_empty() {
        return base_bgra.to_vec();
    }
    let Some(prepared) = prepare_mosaic_base_bgra(base_bgra, width, height, origin, items) else {
        return Vec::new();
    };
    match flatten_via_wic_rt_with_context(
        wic,
        d2d_factory,
        dwrite,
        cache,
        &prepared,
        width,
        height,
        origin,
        items,
    ) {
        Ok(out) => out,
        Err(_) => flatten_annotations_software(base_bgra, width, height, origin, items),
    }
}

/// Flattens mosaic + all vector & DirectWrite CJK text annotations onto a cropped BGRA8 buffer
/// via a WIC + Direct2D software render target (falling back to software rasterizer on error).
///
/// Thin standalone wrapper for callers without a session-scoped WIC/D2D/DWrite context.
#[cfg(windows)]
pub fn flatten_annotations_d2d_wic(
    base_bgra: &[u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Vec<u8> {
    if items.is_empty() {
        return base_bgra.to_vec();
    }
    let _com = ComGuard::init_sta();
    let ctx = (|| -> Result<(IWICImagingFactory, ID2D1Factory, IDWriteFactory), CaptureError> {
        let wic: IWICImagingFactory =
            unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                .map_err(|e| CaptureError::Export(format!("WIC factory: {e}")))?;
        let d2d_factory: ID2D1Factory =
            unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                .map_err(|e| CaptureError::Export(format!("D2D1CreateFactory: {e}")))?;
        let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
            .map_err(|e| CaptureError::Export(format!("DWriteCreateFactory: {e}")))?;
        Ok((wic, d2d_factory, dwrite))
    })();
    match ctx {
        Ok((wic, d2d_factory, dwrite)) => {
            let mut cache = AnnotRenderCache::new(&d2d_factory, &dwrite);
            flatten_annotations_d2d_wic_with_context(
                &wic,
                &d2d_factory,
                &dwrite,
                &mut cache,
                base_bgra,
                width,
                height,
                origin,
                items,
            )
        }
        Err(_) => flatten_annotations_software(base_bgra, width, height, origin, items),
    }
}

#[cfg(windows)]
#[allow(clippy::too_many_arguments)]
fn flatten_via_wic_rt_with_context(
    wic: &IWICImagingFactory,
    d2d_factory: &ID2D1Factory,
    dwrite: &IDWriteFactory,
    cache: &mut AnnotRenderCache,
    mosaiced_bgra: &[u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Result<Vec<u8>, CaptureError> {
    if width == 0 || height == 0 {
        return Err(CaptureError::Export("zero dimensions".into()));
    }
    let rect_w =
        i32::try_from(width).map_err(|_| CaptureError::Export("width exceeds i32::MAX".into()))?;
    let rect_h = i32::try_from(height)
        .map_err(|_| CaptureError::Export("height exceeds i32::MAX".into()))?;
    let stride = width
        .checked_mul(4)
        .ok_or_else(|| CaptureError::Export("stride overflow".into()))?;
    let src_stride = stride as usize;
    let height_usize = height as usize;
    let total_src_bytes = src_stride
        .checked_mul(height_usize)
        .ok_or_else(|| CaptureError::Export("buffer size overflow".into()))?;
    if mosaiced_bgra.len() < total_src_bytes {
        return Err(CaptureError::Export("source buffer too small".into()));
    }

    // Allocate a single writable WIC bitmap and populate base pixels directly via Lock,
    // avoiding the double full-frame allocation of CreateBitmapFromMemory + CreateBitmapFromSource.
    // Base desktop pixels all have alpha=255, so straight BGRA == premultiplied PBGRA.
    let writable = unsafe {
        wic.CreateBitmap(
            width,
            height,
            &GUID_WICPixelFormat32bppPBGRA,
            WICBitmapCacheOnLoad,
        )
    }
    .map_err(|e| CaptureError::Export(format!("WIC CreateBitmap: {e}")))?;

    {
        let lock_rect = WICRect {
            X: 0,
            Y: 0,
            Width: rect_w,
            Height: rect_h,
        };
        let lock = unsafe { writable.Lock(&lock_rect, WICBitmapLockWrite.0 as u32) }
            .map_err(|e| CaptureError::Export(format!("WIC Lock: {e}")))?;
        let mut buf_size = 0u32;
        let mut dst_ptr = std::ptr::null_mut();
        unsafe { lock.GetDataPointer(&mut buf_size, &mut dst_ptr) }
            .map_err(|e| CaptureError::Export(format!("WIC GetDataPointer: {e}")))?;
        let dst_stride = unsafe { lock.GetStride() }
            .map_err(|e| CaptureError::Export(format!("WIC GetStride: {e}")))?
            as usize;
        if dst_ptr.is_null() || dst_stride < src_stride {
            return Err(CaptureError::Export("invalid WIC lock buffer".into()));
        }
        let required_dst = (height_usize - 1)
            .checked_mul(dst_stride)
            .and_then(|n| n.checked_add(src_stride))
            .ok_or_else(|| CaptureError::Export("WIC lock stride overflow".into()))?;
        if (buf_size as usize) < required_dst {
            return Err(CaptureError::Export("WIC lock buffer too small".into()));
        }
        if dst_stride == src_stride {
            unsafe {
                std::ptr::copy_nonoverlapping(mosaiced_bgra.as_ptr(), dst_ptr, total_src_bytes);
            }
        } else {
            for y in 0..height_usize {
                unsafe {
                    std::ptr::copy_nonoverlapping(
                        mosaiced_bgra.as_ptr().add(y * src_stride),
                        dst_ptr.add(y * dst_stride),
                        src_stride,
                    );
                }
            }
        }
    }

    let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
        r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
        pixelFormat: D2D1_PIXEL_FORMAT {
            format: DXGI_FORMAT_B8G8R8A8_UNORM,
            alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
        },
        dpiX: 96.0,
        dpiY: 96.0,
        ..Default::default()
    };
    let rt = unsafe { d2d_factory.CreateWicBitmapRenderTarget(&writable, &rt_props) }
        .map_err(|e| CaptureError::Export(format!("CreateWicBitmapRenderTarget: {e}")))?;
    let brush = unsafe {
        rt.CreateSolidColorBrush(
            &D2D1_COLOR_F {
                r: 1.0,
                g: 0.0,
                b: 0.0,
                a: 1.0,
            },
            None,
        )
    }
    .map_err(|e| CaptureError::Export(format!("CreateSolidColorBrush: {e}")))?;

    unsafe { rt.BeginDraw() };
    let f_origin = (origin.0 as f32, origin.1 as f32);
    for item in items {
        draw_annotation(
            &rt,
            d2d_factory,
            dwrite,
            &brush,
            cache,
            f_origin,
            item,
            false,
            true,
        );
    }
    unsafe { rt.EndDraw(None, None) }
        .map_err(|e| CaptureError::Export(format!("WIC RT EndDraw: {e}")))?;

    let mut out = vec![0u8; total_src_bytes];
    unsafe { writable.CopyPixels(std::ptr::null(), stride, &mut out) }
        .map_err(|e| CaptureError::Export(format!("WIC CopyPixels: {e}")))?;
    for px in out.as_chunks_mut::<4>().0 {
        px[3] = 255;
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn text_format_key_clamps_and_quantizes_font_size() {
        let low = AnnotationStyle {
            font_size: 4.0,
            bold: false,
            ..Default::default()
        };
        let high = AnnotationStyle {
            font_size: 120.0,
            bold: true,
            ..Default::default()
        };
        let mid = AnnotationStyle {
            font_size: 18.25,
            bold: false,
            ..Default::default()
        };
        assert_eq!(
            TextFormatKey::from_style(&low),
            TextFormatKey {
                font_size_tenths: 120,
                bold: false
            }
        );
        assert_eq!(
            TextFormatKey::from_style(&high),
            TextFormatKey {
                font_size_tenths: 640,
                bold: true
            }
        );
        let key_mid = TextFormatKey::from_style(&mid);
        assert_eq!(key_mid.font_size_tenths, 183);
        assert!((key_mid.font_size() - 18.3).abs() < 1e-4);
    }

    #[test]
    fn signatures_detect_interior_point_arrow_and_tail_mutations() {
        let pts_a = vec![
            PointF32::new(10.0, 20.0),
            PointF32::new(30.0, 40.0),
            PointF32::new(50.0, 60.0),
        ];
        let mut pts_b = pts_a.clone();
        pts_b[1] = PointF32::new(30.5, 40.0);
        assert_eq!(
            PolylineSignature::from_points(&pts_a),
            PolylineSignature::from_points(&pts_a)
        );
        assert_ne!(
            PolylineSignature::from_points(&pts_a),
            PolylineSignature::from_points(&pts_b)
        );

        let a1 = ArrowSignature::new(
            PointF32::new(10.0, 10.0),
            PointF32::new(80.0, 50.0),
            3.0,
            ArrowStyle::WeChatTapered,
        );
        let a2 = ArrowSignature::new(
            PointF32::new(10.0, 10.0),
            PointF32::new(80.0, 50.0),
            3.0,
            ArrowStyle::Double,
        );
        let a3 = ArrowSignature::new(
            PointF32::new(11.0, 10.0),
            PointF32::new(80.0, 50.0),
            3.0,
            ArrowStyle::WeChatTapered,
        );
        assert_ne!(a1, a2);
        assert_ne!(a1, a3);

        let t1 = StepTailSignature::new(PointF32::new(40.0, 40.0), PointF32::new(80.0, 70.0));
        let t2 = StepTailSignature::new(PointF32::new(40.0, 40.0), PointF32::new(81.0, 70.0));
        assert_ne!(t1, t2);
    }

    #[test]
    fn compose_translation_2d_preserves_multi_origin_and_non_identity_transforms() {
        let anchor = PointF32::new(420.0, 310.0);
        let pt = PointF32::new(505.5, 388.25);
        let local = PointF32::new(pt.x - anchor.x, pt.y - anchor.y);

        // Multi-monitor origins (primary, negative left monitor, high-res right monitor)
        for origin in [(0.0f32, 0.0f32), (-1920.0, 120.0), (2560.0, -400.0)] {
            let ident = [1.0, 0.0, 0.0, 1.0, 0.0, 0.0];
            let m = compose_translation_2d(ident, anchor.x - origin.0, anchor.y - origin.1);
            let mapped_x = local.x * m[0] + local.y * m[2] + m[4];
            let mapped_y = local.x * m[1] + local.y * m[3] + m[5];
            assert!((mapped_x - (pt.x - origin.0)).abs() < 1e-4);
            assert!((mapped_y - (pt.y - origin.1)).abs() < 1e-4);
        }

        // Non-identity existing render target transform (scale 2x + offset (10, -5))
        let prev = [2.0, 0.0, 0.0, 2.0, 10.0, -5.0];
        let m = compose_translation_2d(prev, 15.0, -8.0);
        let mapped_x = local.x * m[0] + local.y * m[2] + m[4];
        let mapped_y = local.x * m[1] + local.y * m[3] + m[5];
        let expected_x = (local.x + 15.0) * 2.0 + 10.0;
        let expected_y = (local.y - 8.0) * 2.0 - 5.0;
        assert!((mapped_x - expected_x).abs() < 1e-4);
        assert!((mapped_y - expected_y).abs() < 1e-4);
    }

    #[test]
    fn live_text_metric_cache_hits_evicts_and_distinguishes_styles() {
        let mut cache = LiveTextMetricCache::default();
        let k1 = TextFormatKey {
            font_size_tenths: 180,
            bold: false,
        };
        let k2 = TextFormatKey {
            font_size_tenths: 180,
            bold: true,
        };

        cache.insert(k1, "你好", (36.0, 24.0));
        cache.insert(k1, "你好世界", (72.0, 24.0));
        assert_eq!(cache.get(k1, "你好"), Some((36.0, 24.0)));
        assert_eq!(cache.get(k1, "你好世界"), Some((72.0, 24.0)));
        assert_eq!(cache.get(k2, "你好"), None);

        // Bounded capacity evicts oldest entry
        cache.insert(k2, "你好", (38.0, 24.0));
        cache.insert(k1, "line3", (50.0, 24.0));
        cache.insert(k1, "line4", (60.0, 24.0));
        assert_eq!(cache.len(), LiveTextMetricCache::MAX_ENTRIES);
        assert_eq!(cache.get(k1, "你好"), None);
        assert_eq!(cache.get(k1, "line4"), Some((60.0, 24.0)));

        cache.clear();
        assert_eq!(cache.len(), 0);
    }

    fn assert_pt_near(actual: PointF32, expected: PointF32) {
        assert!(
            (actual.x - expected.x).abs() < 1e-4 && (actual.y - expected.y).abs() < 1e-4,
            "point mismatch: actual={actual:?}, expected={expected:?}"
        );
    }

    #[test]
    fn compute_arrow_geometry_handles_degenerate_guard_and_all_three_styles() {
        let start = PointF32::new(10.0, 20.0);

        // Degenerate guard: len == 0.0 and len == 2.0 must return None for all styles.
        for end in [start, PointF32::new(12.0, 20.0)] {
            for style in [
                ArrowStyle::WeChatTapered,
                ArrowStyle::Classic,
                ArrowStyle::Double,
            ] {
                assert_eq!(compute_arrow_geometry(start, end, 4.0, style), None);
            }
        }

        // Horizontal arrow of length 100.0, stroke 4.0:
        // ux = 1, uy = 0, px = 0, py = 1
        // head_len = min(4.0 * 4.5 + 10.0, 100.0 * 0.45) = min(28.0, 45.0) = 28.0
        // head_half_w = 4.0 * 2.4 + 4.5 = 14.1
        let end = PointF32::new(110.0, 20.0);

        let ArrowGeometry::WeChatTapered(pts) =
            compute_arrow_geometry(start, end, 4.0, ArrowStyle::WeChatTapered)
                .expect("valid tapered arrow")
        else {
            panic!("expected WeChatTapered");
        };
        // tail_hw = max(4.0 * 0.35, 1.0) = 1.4
        // neck_hw = max(4.0 * 1.15, 2.6) = 4.6
        // neck_x = 100.0 - 28.0 * 0.85 = 76.2, base_x = 100.0 - 28.0 = 72.0
        assert_pt_near(pts[0], PointF32::new(0.0, 1.4));
        assert_pt_near(pts[1], PointF32::new(76.2, 4.6));
        assert_pt_near(pts[2], PointF32::new(72.0, 14.1));
        assert_pt_near(pts[3], PointF32::new(100.0, 0.0));
        assert_pt_near(pts[4], PointF32::new(72.0, -14.1));
        assert_pt_near(pts[5], PointF32::new(76.2, -4.6));
        assert_pt_near(pts[6], PointF32::new(0.0, -1.4));

        let ArrowGeometry::Classic(tri) =
            compute_arrow_geometry(start, end, 4.0, ArrowStyle::Classic)
                .expect("valid classic arrow")
        else {
            panic!("expected Classic");
        };
        assert_pt_near(tri[0], PointF32::new(100.0, 0.0));
        assert_pt_near(tri[1], PointF32::new(72.0, 14.1));
        assert_pt_near(tri[2], PointF32::new(72.0, -14.1));

        let ArrowGeometry::Double {
            end_head,
            start_head,
        } = compute_arrow_geometry(start, end, 4.0, ArrowStyle::Double)
            .expect("valid double arrow")
        else {
            panic!("expected Double");
        };
        assert_pt_near(end_head[0], PointF32::new(100.0, 0.0));
        assert_pt_near(end_head[1], PointF32::new(72.0, 14.1));
        assert_pt_near(end_head[2], PointF32::new(72.0, -14.1));
        assert_pt_near(start_head[0], PointF32::new(0.0, 0.0));
        assert_pt_near(start_head[1], PointF32::new(28.0, 14.1));
        assert_pt_near(start_head[2], PointF32::new(28.0, -14.1));

        // Short arrow (len = 20.0) clamps head_len to len * 0.45 = 9.0.
        let ArrowGeometry::Classic(short_tri) =
            compute_arrow_geometry(start, PointF32::new(30.0, 20.0), 4.0, ArrowStyle::Classic)
                .expect("valid short arrow")
        else {
            panic!("expected Classic");
        };
        assert_pt_near(short_tri[1], PointF32::new(11.0, 14.1));
        assert_pt_near(short_tri[2], PointF32::new(11.0, -14.1));
    }

    #[test]
    fn compute_step_tail_triangle_respects_length_threshold_and_orientation() {
        let center = PointF32::new(50.0, 50.0);
        // Degenerate guard: len == 0.0 and len == 12.0 return None.
        assert_eq!(compute_step_tail_triangle(center, center), None);
        assert_eq!(
            compute_step_tail_triangle(center, PointF32::new(62.0, 50.0)),
            None
        );

        // Just above threshold: dx = 0, dy = 20 -> px = -1, py = 0.
        let tri =
            compute_step_tail_triangle(center, PointF32::new(50.0, 70.0)).expect("valid step tail");
        assert_pt_near(tri[0], PointF32::new(0.0, 20.0));
        assert_pt_near(tri[1], PointF32::new(-5.5, 0.0));
        assert_pt_near(tri[2], PointF32::new(5.5, 0.0));
    }

    #[test]
    fn bt601_luma_and_step_badge_text_color_match_exact_175_176_boundary() {
        // Exact boundary grays: luma == 175 -> white text; luma == 176 -> dark text.
        assert_eq!(bt601_luma(Rgba::rgb(175, 175, 175)), 175);
        assert_eq!(bt601_luma(Rgba::rgb(176, 176, 176)), 176);
        assert_eq!(
            step_badge_text_color(Rgba::rgb(175, 175, 175)),
            Rgba::rgb(255, 255, 255)
        );
        assert_eq!(
            step_badge_text_color(Rgba::rgb(176, 176, 176)),
            Rgba::rgb(24, 24, 24)
        );

        // Weighted RGB boundary:
        // (255*299 + 169*587 + 0*114) / 1000 = 175448 / 1000 = 175 -> white
        // (255*299 + 170*587 + 0*114) / 1000 = 176035 / 1000 = 176 -> dark
        assert_eq!(bt601_luma(Rgba::rgb(255, 169, 0)), 175);
        assert_eq!(bt601_luma(Rgba::rgb(255, 170, 0)), 176);
        assert_eq!(
            step_badge_text_color(Rgba::rgb(255, 169, 0)),
            Rgba::rgb(255, 255, 255)
        );
        assert_eq!(
            step_badge_text_color(Rgba::rgb(255, 170, 0)),
            Rgba::rgb(24, 24, 24)
        );

        assert_eq!(
            step_badge_text_color(Rgba::rgb(0, 0, 0)),
            Rgba::rgb(255, 255, 255)
        );
        assert_eq!(
            step_badge_text_color(Rgba::rgb(255, 255, 255)),
            Rgba::rgb(24, 24, 24)
        );
    }

    #[test]
    fn text_fallback_estimation_and_pill_rect_match_expected_formulas() {
        // Empty string falls back to 1-char space; font size clamps to [12.0, 64.0].
        let (w_empty, h_empty) = estimate_text_block_fallback("", 8.0);
        assert!((w_empty - 12.0 * 0.65).abs() < 1e-4);
        assert!((h_empty - 12.0 * 1.35).abs() < 1e-4);

        // Multiline text with oversized font clamped to 64.0.
        let (w_multi, h_multi) = estimate_text_block_fallback("ab\ncd", 100.0);
        assert!((w_multi - 5.0 * 64.0 * 0.65).abs() < 1e-4);
        assert!((h_multi - 2.0 * 64.0 * 1.35).abs() < 1e-4);

        // Background pill padding (+8x, +4y, radius 6).
        let pill = compute_text_pill_rect(PointF32::new(100.0, 40.0), (80.0, 24.0));
        assert_eq!(
            pill,
            TextPillRect {
                left: 92.0,
                top: 36.0,
                right: 188.0,
                bottom: 68.0,
                radius_x: 6.0,
                radius_y: 6.0,
            }
        );
    }

    #[test]
    fn prepare_mosaic_base_bgra_borrows_without_mosaic_and_clones_with_mosaic() {
        use dland_core::annotation::{MosaicMode, MosaicShape, RectI32};

        let w = 16u32;
        let h = 12u32;
        let expected = (w * h * 4) as usize;
        let mut base = vec![0u8; expected + 16];
        for (i, byte) in base.iter_mut().enumerate() {
            *byte = (i % 251) as u8;
        }

        // Vector/text-only annotations must borrow `&base[..expected]` directly with zero clone.
        let non_mosaic_items = vec![
            Annotation {
                id: 1,
                kind: AnnotationKind::Arrow {
                    start: PointF32::new(1.0, 2.0),
                    end: PointF32::new(12.0, 10.0),
                    style: ArrowStyle::WeChatTapered,
                },
                style: AnnotationStyle::default(),
            },
            Annotation {
                id: 2,
                kind: AnnotationKind::Text {
                    pos: PointF32::new(2.0, 2.0),
                    content: "你好 DLAND".to_string(),
                },
                style: AnnotationStyle::default(),
            },
        ];
        let borrowed = prepare_mosaic_base_bgra(&base, w, h, (0, 0), &non_mosaic_items)
            .expect("valid non-mosaic buffer");
        match borrowed {
            Cow::Borrowed(slice) => {
                assert_eq!(slice.len(), expected);
                assert!(std::ptr::eq(slice.as_ptr(), base.as_ptr()));
            }
            Cow::Owned(_) => panic!("expected zero-copy Cow::Borrowed when no mosaic exists"),
        }

        // Presence of a mosaic annotation must produce an owned buffer matching apply_mosaic_annotations.
        let mut with_mosaic = non_mosaic_items;
        with_mosaic.push(Annotation {
            id: 3,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(2, 2, 10, 8)),
                intensity: 4.0,
            },
            style: AnnotationStyle::default(),
        });
        let owned = prepare_mosaic_base_bgra(&base, w, h, (0, 0), &with_mosaic)
            .expect("valid mosaic buffer");
        match owned {
            Cow::Owned(buf) => {
                let ref_buf = apply_mosaic_annotations(&base, w, h, (0, 0), &with_mosaic);
                assert_eq!(buf, ref_buf);
            }
            Cow::Borrowed(_) => panic!("expected Cow::Owned when mosaic annotation exists"),
        }

        // Degenerate dimensions or truncated buffers return None.
        assert!(prepare_mosaic_base_bgra(&base, 0, h, (0, 0), &with_mosaic).is_none());
        assert!(prepare_mosaic_base_bgra(&base, w, 0, (0, 0), &with_mosaic).is_none());
        assert!(
            prepare_mosaic_base_bgra(&base[..expected - 4], w, h, (0, 0), &with_mosaic).is_none()
        );
    }

    #[cfg(windows)]
    mod win32_tests {
        use super::*;
        use dland_core::annotation::{RectI32, WECHAT_PALETTE};

        struct TestWicTarget {
            brush: ID2D1SolidColorBrush,
            rt: ID2D1RenderTarget,
            writable: windows::Win32::Graphics::Imaging::IWICBitmap,
            dwrite: IDWriteFactory,
            d2d_factory: ID2D1Factory,
            width: u32,
            height: u32,
            // Must be dropped last so `CoUninitialize()` runs only after all COM objects are released.
            _com: ComGuard,
        }

        impl TestWicTarget {
            fn new(width: u32, height: u32) -> Self {
                let _com = ComGuard::init_sta();
                let wic: IWICImagingFactory = unsafe {
                    CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)
                }
                .expect("WIC factory");
                let stride = width * 4;
                let base = vec![255u8; (stride * height) as usize];
                let wic_bmp = unsafe {
                    wic.CreateBitmapFromMemory(
                        width,
                        height,
                        &GUID_WICPixelFormat32bppPBGRA,
                        stride,
                        &base,
                    )
                }
                .expect("CreateBitmapFromMemory");
                let writable =
                    unsafe { wic.CreateBitmapFromSource(&wic_bmp, WICBitmapCacheOnLoad) }
                        .expect("CreateBitmapFromSource");
                let d2d_factory: ID2D1Factory =
                    unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                        .expect("D2D1CreateFactory");
                let dwrite: IDWriteFactory =
                    unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
                        .expect("DWriteCreateFactory");
                let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
                    r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                    ..Default::default()
                };
                let rt = unsafe { d2d_factory.CreateWicBitmapRenderTarget(&writable, &rt_props) }
                    .expect("CreateWicBitmapRenderTarget");
                let brush = unsafe {
                    rt.CreateSolidColorBrush(
                        &D2D1_COLOR_F {
                            r: 1.0,
                            g: 0.0,
                            b: 0.0,
                            a: 1.0,
                        },
                        None,
                    )
                }
                .expect("CreateSolidColorBrush");
                Self {
                    _com,
                    d2d_factory,
                    dwrite,
                    writable,
                    rt,
                    brush,
                    width,
                    height,
                }
            }

            fn read_bgra(&self) -> Vec<u8> {
                let stride = self.width * 4;
                let mut out = vec![0u8; (stride * self.height) as usize];
                unsafe { self.writable.CopyPixels(std::ptr::null(), stride, &mut out) }
                    .expect("CopyPixels");
                out
            }
        }

        fn build_30_mixed_annotations() -> Vec<Annotation> {
            let mut items = Vec::with_capacity(30);
            for i in 0..30u64 {
                let id = i + 1;
                let col = WECHAT_PALETTE[(i as usize) % WECHAT_PALETTE.len()];
                let base_x = 20.0 + ((i % 6) as f32) * 55.0;
                let base_y = 20.0 + ((i / 6) as f32) * 55.0;
                let style = AnnotationStyle {
                    color: col,
                    stroke_width: 2.0 + (i % 4) as f32,
                    dashed: i % 5 == 0,
                    font_size: if i % 2 == 0 { 16.0 } else { 20.0 },
                    bold: i % 3 == 0,
                    text_bg_pill: i % 2 == 0,
                    ..Default::default()
                };
                let kind = match i % 6 {
                    0 => AnnotationKind::Freehand(vec![
                        PointF32::new(base_x, base_y),
                        PointF32::new(base_x + 12.0, base_y + 8.0),
                        PointF32::new(base_x + 28.0, base_y + 4.0),
                        PointF32::new(base_x + 42.0, base_y + 22.0),
                    ]),
                    1 => AnnotationKind::Highlighter(vec![
                        PointF32::new(base_x, base_y + 10.0),
                        PointF32::new(base_x + 40.0, base_y + 12.0),
                    ]),
                    2 => AnnotationKind::Arrow {
                        start: PointF32::new(base_x, base_y),
                        end: PointF32::new(base_x + 44.0, base_y + 24.0),
                        style: match (i / 6) % 3 {
                            0 => ArrowStyle::WeChatTapered,
                            1 => ArrowStyle::Classic,
                            _ => ArrowStyle::Double,
                        },
                    },
                    3 => AnnotationKind::StepBadge {
                        center: PointF32::new(base_x + 18.0, base_y + 18.0),
                        number: (i / 6 + 1) as u32,
                        tail: Some(PointF32::new(base_x + 44.0, base_y + 38.0)),
                    },
                    4 => AnnotationKind::Text {
                        pos: PointF32::new(base_x, base_y),
                        content: format!("标注测试{}", i),
                    },
                    _ => AnnotationKind::Rect {
                        rect: RectI32::new(base_x as i32, base_y as i32, 36, 26),
                    },
                };
                items.push(Annotation { id, kind, style });
            }
            items
        }

        #[test]
        fn steady_state_redraw_of_30_mixed_annotations_and_live_ime_has_zero_com_rebuilds() {
            let target = TestWicTarget::new(400, 320);
            let mut cache = AnnotRenderCache::new(&target.d2d_factory, &target.dwrite);
            let items = build_30_mixed_annotations();
            let ime_style = AnnotationStyle {
                font_size: 18.0,
                bold: false,
                text_bg_pill: false,
                ..Default::default()
            };

            // Warm-up frame populates cache.
            unsafe { target.rt.BeginDraw() };
            for item in &items {
                draw_annotation(
                    &target.rt,
                    &target.d2d_factory,
                    &target.dwrite,
                    &target.brush,
                    &mut cache,
                    (0.0, 0.0),
                    item,
                    item.id == 1,
                    true,
                );
            }
            draw_text_annotation(
                &target.rt,
                &target.dwrite,
                &target.brush,
                &mut cache,
                PointF32::new(16.0, 260.0),
                "正在输入中文IME",
                &ime_style,
            );
            let _ = measure_text_block(&target.dwrite, &mut cache, "正在输入", &ime_style);
            let _ = measure_text_block(&target.dwrite, &mut cache, "正在输入中文IME", &ime_style);
            unsafe { target.rt.EndDraw(None, None) }.expect("warm-up EndDraw");

            // Steady-state redraw must not create any stroke styles, path geometries,
            // text formats, text layouts, or call smooth_polyline.
            cache.reset_stats();
            unsafe { target.rt.BeginDraw() };
            for item in &items {
                draw_annotation(
                    &target.rt,
                    &target.d2d_factory,
                    &target.dwrite,
                    &target.brush,
                    &mut cache,
                    (0.0, 0.0),
                    item,
                    item.id == 1,
                    true,
                );
            }
            draw_text_annotation(
                &target.rt,
                &target.dwrite,
                &target.brush,
                &mut cache,
                PointF32::new(16.0, 260.0),
                "正在输入中文IME",
                &ime_style,
            );
            let _ = measure_text_block(&target.dwrite, &mut cache, "正在输入", &ime_style);
            let _ = measure_text_block(&target.dwrite, &mut cache, "正在输入中文IME", &ime_style);
            unsafe { target.rt.EndDraw(None, None) }.expect("steady-state EndDraw");

            let stats = cache.stats();
            assert_eq!(stats.stroke_style_creates, 0);
            assert_eq!(stats.path_geometry_creates, 0);
            assert_eq!(stats.text_format_creates, 0);
            assert_eq!(stats.text_layout_creates, 0);
            assert_eq!(stats.smooth_polyline_calls, 0);
            assert!(stats.geometry_cache_hits >= 20);
            assert!(stats.text_layout_cache_hits >= 6);
            assert_eq!(stats.live_measure_cache_hits, 2);
        }

        #[test]
        fn cache_invalidation_pruning_and_transient_preview_isolation() {
            let target = TestWicTarget::new(256, 256);
            let mut cache = AnnotRenderCache::new(&target.d2d_factory, &target.dwrite);
            let mut items = vec![
                Annotation {
                    id: 10,
                    kind: AnnotationKind::Freehand(vec![
                        PointF32::new(20.0, 20.0),
                        PointF32::new(60.0, 50.0),
                        PointF32::new(110.0, 35.0),
                    ]),
                    style: AnnotationStyle::default(),
                },
                Annotation {
                    id: 11,
                    kind: AnnotationKind::Text {
                        pos: PointF32::new(30.0, 90.0),
                        content: "初始文本".into(),
                    },
                    style: AnnotationStyle::default(),
                },
            ];

            unsafe { target.rt.BeginDraw() };
            for item in &items {
                draw_annotation(
                    &target.rt,
                    &target.d2d_factory,
                    &target.dwrite,
                    &target.brush,
                    &mut cache,
                    (0.0, 0.0),
                    item,
                    false,
                    true,
                );
            }
            // Transient dragging preview (id=0, cache_geometry=false) must NOT enter cache.
            let preview = Annotation {
                id: 0,
                kind: AnnotationKind::Arrow {
                    start: PointF32::new(10.0, 10.0),
                    end: PointF32::new(120.0, 120.0),
                    style: ArrowStyle::WeChatTapered,
                },
                style: AnnotationStyle::default(),
            };
            draw_annotation(
                &target.rt,
                &target.d2d_factory,
                &target.dwrite,
                &target.brush,
                &mut cache,
                (0.0, 0.0),
                &preview,
                false,
                false,
            );
            unsafe { target.rt.EndDraw(None, None) }.expect("EndDraw");
            assert_eq!(cache.cached_annotation_count(), 2);

            // Modify both items -> must invalidate and rebuild both entries.
            if let AnnotationKind::Freehand(pts) = &mut items[0].kind {
                pts.push(PointF32::new(150.0, 80.0));
            }
            if let AnnotationKind::Text { content, .. } = &mut items[1].kind {
                *content = "修改后的文本".into();
            }
            cache.reset_stats();
            unsafe { target.rt.BeginDraw() };
            for item in &items {
                draw_annotation(
                    &target.rt,
                    &target.d2d_factory,
                    &target.dwrite,
                    &target.brush,
                    &mut cache,
                    (0.0, 0.0),
                    item,
                    false,
                    true,
                );
            }
            unsafe { target.rt.EndDraw(None, None) }.expect("EndDraw after modify");
            assert_eq!(cache.stats().path_geometry_creates, 1);
            assert_eq!(cache.stats().smooth_polyline_calls, 1);
            assert_eq!(cache.stats().text_layout_creates, 1);

            // Remove item 11 -> prune_stale evicts it.
            items.pop();
            cache.prune_stale(&items);
            assert_eq!(cache.cached_annotation_count(), 1);
        }

        #[test]
        fn multi_origin_rendering_is_pixel_identical_and_restores_transform() {
            let origin_offset = (-1920.0f32, 340.0f32);
            let items_origin_zero = vec![
                Annotation {
                    id: 1,
                    kind: AnnotationKind::Freehand(vec![
                        PointF32::new(20.0, 30.0),
                        PointF32::new(80.0, 60.0),
                        PointF32::new(140.0, 40.0),
                    ]),
                    style: AnnotationStyle::default(),
                },
                Annotation {
                    id: 2,
                    kind: AnnotationKind::Arrow {
                        start: PointF32::new(30.0, 120.0),
                        end: PointF32::new(170.0, 150.0),
                        style: ArrowStyle::WeChatTapered,
                    },
                    style: AnnotationStyle::default(),
                },
                Annotation {
                    id: 3,
                    kind: AnnotationKind::StepBadge {
                        center: PointF32::new(60.0, 190.0),
                        number: 1,
                        tail: Some(PointF32::new(110.0, 210.0)),
                    },
                    style: AnnotationStyle::default(),
                },
            ];
            let mut items_shifted = items_origin_zero.clone();
            for item in &mut items_shifted {
                item.translate(origin_offset.0, origin_offset.1);
            }

            let t1 = TestWicTarget::new(240, 240);
            let mut c1 = AnnotRenderCache::new(&t1.d2d_factory, &t1.dwrite);
            let custom_xform = Matrix3x2 {
                M11: 1.0,
                M12: 0.0,
                M21: 0.0,
                M22: 1.0,
                M31: 2.0,
                M32: 3.0,
            };
            unsafe {
                t1.rt.BeginDraw();
                t1.rt.SetTransform(&custom_xform);
            }
            for item in &items_origin_zero {
                draw_annotation(
                    &t1.rt,
                    &t1.d2d_factory,
                    &t1.dwrite,
                    &t1.brush,
                    &mut c1,
                    (0.0, 0.0),
                    item,
                    false,
                    true,
                );
            }
            let mut after_xform = Matrix3x2::default();
            unsafe { t1.rt.GetTransform(&mut after_xform) };
            assert_eq!(after_xform, custom_xform);
            unsafe { t1.rt.EndDraw(None, None) }.expect("t1 EndDraw");

            let t2 = TestWicTarget::new(240, 240);
            let mut c2 = AnnotRenderCache::new(&t2.d2d_factory, &t2.dwrite);
            unsafe {
                t2.rt.BeginDraw();
                t2.rt.SetTransform(&custom_xform);
            }
            for item in &items_shifted {
                draw_annotation(
                    &t2.rt,
                    &t2.d2d_factory,
                    &t2.dwrite,
                    &t2.brush,
                    &mut c2,
                    origin_offset,
                    item,
                    false,
                    true,
                );
            }
            unsafe { t2.rt.EndDraw(None, None) }.expect("t2 EndDraw");

            assert_eq!(t1.read_bgra(), t2.read_bgra());
        }

        /// Reference legacy implementation using double WIC bitmap copy
        /// (`CreateBitmapFromMemory` + `CreateBitmapFromSource`) for pixel-exact regression checks.
        fn legacy_flatten_reference(
            base_bgra: &[u8],
            width: u32,
            height: u32,
            origin: (i32, i32),
            items: &[Annotation],
        ) -> Vec<u8> {
            let _com = ComGuard::init_sta();
            let mosaiced = apply_mosaic_annotations(base_bgra, width, height, origin, items);
            let wic: IWICImagingFactory =
                unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                    .expect("WIC factory");
            let stride = width * 4;
            let wic_bmp = unsafe {
                wic.CreateBitmapFromMemory(
                    width,
                    height,
                    &GUID_WICPixelFormat32bppPBGRA,
                    stride,
                    &mosaiced,
                )
            }
            .expect("CreateBitmapFromMemory");
            let writable = unsafe { wic.CreateBitmapFromSource(&wic_bmp, WICBitmapCacheOnLoad) }
                .expect("CreateBitmapFromSource");
            let d2d_factory: ID2D1Factory =
                unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                    .expect("D2D1CreateFactory");
            let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
                .expect("DWriteCreateFactory");
            let mut cache = AnnotRenderCache::new(&d2d_factory, &dwrite);
            let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
                r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX: 96.0,
                dpiY: 96.0,
                ..Default::default()
            };
            let rt = unsafe { d2d_factory.CreateWicBitmapRenderTarget(&writable, &rt_props) }
                .expect("CreateWicBitmapRenderTarget");
            let brush = unsafe {
                rt.CreateSolidColorBrush(
                    &D2D1_COLOR_F {
                        r: 1.0,
                        g: 0.0,
                        b: 0.0,
                        a: 1.0,
                    },
                    None,
                )
            }
            .expect("CreateSolidColorBrush");
            unsafe { rt.BeginDraw() };
            let f_origin = (origin.0 as f32, origin.1 as f32);
            for item in items {
                draw_annotation(
                    &rt,
                    &d2d_factory,
                    &dwrite,
                    &brush,
                    &mut cache,
                    f_origin,
                    item,
                    false,
                    true,
                );
            }
            unsafe { rt.EndDraw(None, None) }.expect("EndDraw");
            let mut out = vec![0u8; (stride as usize) * (height as usize)];
            unsafe { writable.CopyPixels(std::ptr::null(), stride, &mut out) }.expect("CopyPixels");
            for px in out.as_chunks_mut::<4>().0 {
                px[3] = 255;
            }
            out
        }

        #[test]
        fn single_wic_bitmap_flatten_matches_legacy_double_copy_pixel_for_pixel() {
            use dland_core::annotation::{MosaicMode, MosaicShape};

            let w = 360u32;
            let h = 280u32;
            let mut base = vec![0u8; (w * h * 4) as usize];
            for y in 0..h {
                for x in 0..w {
                    let off = ((y * w + x) * 4) as usize;
                    base[off] = ((x * 3 + y) % 256) as u8;
                    base[off + 1] = ((x + y * 5) % 256) as u8;
                    base[off + 2] = ((x * 7 + y * 2) % 256) as u8;
                    base[off + 3] = 255;
                }
            }

            let _com = ComGuard::init_sta();
            let wic: IWICImagingFactory =
                unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                    .expect("WIC factory");
            let d2d_factory: ID2D1Factory =
                unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                    .expect("D2D1CreateFactory");
            let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
                .expect("DWriteCreateFactory");
            let mut cache = AnnotRenderCache::new(&d2d_factory, &dwrite);

            // 1. Without mosaic (zero-clone base_bgra path + single WIC bitmap).
            let items_no_mosaic = build_30_mixed_annotations();
            let expected_no_mosaic =
                legacy_flatten_reference(&base, w, h, (0, 0), &items_no_mosaic);
            let actual_no_mosaic = flatten_annotations_d2d_wic_with_context(
                &wic,
                &d2d_factory,
                &dwrite,
                &mut cache,
                &base,
                w,
                h,
                (0, 0),
                &items_no_mosaic,
            );
            assert_eq!(actual_no_mosaic, expected_no_mosaic);

            // Standalone wrapper also matches byte-for-byte.
            let wrapper_out = flatten_annotations_d2d_wic(&base, w, h, (0, 0), &items_no_mosaic);
            assert_eq!(wrapper_out, expected_no_mosaic);

            // 2. With mosaic + vector + CJK text annotations.
            let mut items_with_mosaic = items_no_mosaic;
            items_with_mosaic.push(Annotation {
                id: 999,
                kind: AnnotationKind::Mosaic {
                    mode: MosaicMode::Pixelate,
                    shape: MosaicShape::Rect(RectI32::new(40, 40, 120, 90)),
                    intensity: 8.0,
                },
                style: AnnotationStyle::default(),
            });
            let expected_with_mosaic =
                legacy_flatten_reference(&base, w, h, (0, 0), &items_with_mosaic);
            let actual_with_mosaic = flatten_annotations_d2d_wic_with_context(
                &wic,
                &d2d_factory,
                &dwrite,
                &mut cache,
                &base,
                w,
                h,
                (0, 0),
                &items_with_mosaic,
            );
            assert_eq!(actual_with_mosaic, expected_with_mosaic);
        }

        #[test]
        fn shared_context_flatten_reuses_annot_cache_across_frames() {
            let w = 360u32;
            let h = 280u32;
            let base = vec![240u8; (w * h * 4) as usize];
            let items = build_30_mixed_annotations();

            let _com = ComGuard::init_sta();
            let wic: IWICImagingFactory =
                unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                    .expect("WIC factory");
            let d2d_factory: ID2D1Factory =
                unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                    .expect("D2D1CreateFactory");
            let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
                .expect("DWriteCreateFactory");
            let mut cache = AnnotRenderCache::new(&d2d_factory, &dwrite);

            let first = flatten_annotations_d2d_wic_with_context(
                &wic,
                &d2d_factory,
                &dwrite,
                &mut cache,
                &base,
                w,
                h,
                (0, 0),
                &items,
            );
            assert!(cache.stats().path_geometry_creates > 0);
            assert!(cache.stats().text_layout_creates > 0);

            cache.reset_stats();
            let second = flatten_annotations_d2d_wic_with_context(
                &wic,
                &d2d_factory,
                &dwrite,
                &mut cache,
                &base,
                w,
                h,
                (0, 0),
                &items,
            );
            assert_eq!(first, second);
            assert_eq!(cache.stats().stroke_style_creates, 0);
            assert_eq!(cache.stats().path_geometry_creates, 0);
            assert_eq!(cache.stats().text_format_creates, 0);
            assert_eq!(cache.stats().text_layout_creates, 0);
            assert_eq!(cache.stats().smooth_polyline_calls, 0);
        }

        #[test]
        #[ignore = "manual Windows performance benchmark for 1080p/4K preset switch and flatten reuse"]
        fn bench_1080p_and_4k_beautify_preset_switch_and_flatten_reuse() {
            use std::time::Instant;

            use crate::beautify::{BeautifyOptions, BeautifyPreset, apply_beautify_frame};
            use crate::overlay::{BeautifyPreviewPlan, sync_beautify_preview_with};

            let _com = ComGuard::init_sta();
            let wic: IWICImagingFactory =
                unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                    .expect("WIC factory");
            let d2d_factory: ID2D1Factory =
                unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                    .expect("D2D1CreateFactory");
            let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
                .expect("DWriteCreateFactory");
            let items = build_30_mixed_annotations();

            for (label, w, h) in [("1080p", 1920u32, 1080u32), ("4K", 3840u32, 2160u32)] {
                let base = vec![200u8; (w * h * 4) as usize];
                let sel = RectI32::new(0, 0, w as i32, h as i32);

                // Cold standalone flatten vs warm shared-context flatten.
                let t_cold = Instant::now();
                for _ in 0..3 {
                    let _ = legacy_flatten_reference(&base, w, h, (0, 0), &items);
                }
                let cold_ms = t_cold.elapsed().as_secs_f64() * 1000.0 / 3.0;

                let mut cache = AnnotRenderCache::new(&d2d_factory, &dwrite);
                let _ = flatten_annotations_d2d_wic_with_context(
                    &wic,
                    &d2d_factory,
                    &dwrite,
                    &mut cache,
                    &base,
                    w,
                    h,
                    (0, 0),
                    &items,
                );
                cache.reset_stats();
                let t_warm = Instant::now();
                for _ in 0..3 {
                    let _ = flatten_annotations_d2d_wic_with_context(
                        &wic,
                        &d2d_factory,
                        &dwrite,
                        &mut cache,
                        &base,
                        w,
                        h,
                        (0, 0),
                        &items,
                    );
                }
                let warm_ms = t_warm.elapsed().as_secs_f64() * 1000.0 / 3.0;
                assert_eq!(cache.stats().path_geometry_creates, 0);
                assert_eq!(cache.stats().text_layout_creates, 0);

                // Preset switch with tiered cache (0 flatten calls).
                let mut plan = BeautifyPreviewPlan::default();
                let mut bmp: Option<(u32, u32)> = None;
                let mut flatten_calls = 0usize;
                sync_beautify_preview_with(
                    &mut plan,
                    &mut bmp,
                    true,
                    Some(sel),
                    (0, 0),
                    1,
                    BeautifyPreset::Sunset,
                    false,
                    true,
                    |r| {
                        flatten_calls += 1;
                        let flat = flatten_annotations_d2d_wic_with_context(
                            &wic,
                            &d2d_factory,
                            &dwrite,
                            &mut cache,
                            &base,
                            w,
                            h,
                            (0, 0),
                            &items,
                        );
                        Some((r, w, h, flat))
                    },
                    apply_beautify_frame,
                    |bw, bh, _| -> Result<(u32, u32), ()> { Ok((bw, bh)) },
                );

                let t_switch = Instant::now();
                for preset in [
                    BeautifyPreset::Ocean,
                    BeautifyPreset::Lavender,
                    BeautifyPreset::Graphite,
                    BeautifyPreset::Sunset,
                ] {
                    sync_beautify_preview_with(
                        &mut plan,
                        &mut bmp,
                        true,
                        Some(sel),
                        (0, 0),
                        1,
                        preset,
                        false,
                        true,
                        |_| {
                            flatten_calls += 1;
                            None
                        },
                        apply_beautify_frame,
                        |bw, bh, _| -> Result<(u32, u32), ()> { Ok((bw, bh)) },
                    );
                }
                let switch_ms = t_switch.elapsed().as_secs_f64() * 1000.0 / 4.0;
                assert_eq!(flatten_calls, 1);

                // Compare against uncached preset switch (flatten + beautify every switch).
                let t_uncached = Instant::now();
                for preset in [
                    BeautifyPreset::Ocean,
                    BeautifyPreset::Lavender,
                    BeautifyPreset::Graphite,
                    BeautifyPreset::Sunset,
                ] {
                    let flat = legacy_flatten_reference(&base, w, h, (0, 0), &items);
                    let _ = apply_beautify_frame(
                        w,
                        h,
                        &flat,
                        &BeautifyOptions {
                            preset,
                            ..Default::default()
                        },
                    );
                }
                let uncached_ms = t_uncached.elapsed().as_secs_f64() * 1000.0 / 4.0;
                eprintln!(
                    "[{label}] flatten cold={cold_ms:.2}ms warm={warm_ms:.2}ms | preset switch uncached={uncached_ms:.2}ms tiered={switch_ms:.2}ms"
                );
            }
        }
    }
}
