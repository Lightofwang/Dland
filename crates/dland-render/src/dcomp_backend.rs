//! DirectComposition swap-chain host for premultiplied 240fps+ transparent rendering.

use dland_core::activity::IslandActivity;
use dland_core::island_state::{PILL_MAX_WIDTH, PILL_MIN_WIDTH};
use windows::Win32::Foundation::{CloseHandle, D2DERR_RECREATE_TARGET, HANDLE, HWND};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_SIZE_U, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_COMPOSITE_MODE_SOURCE_OVER,
    D2D1_PIXEL_FORMAT,
};
use windows::Win32::Graphics::Direct2D::{
    CLSID_D2D1DirectionalBlur, D2D1_BITMAP_BRUSH_PROPERTIES1, D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
    D2D1_BITMAP_OPTIONS_NONE, D2D1_BITMAP_OPTIONS_TARGET, D2D1_BITMAP_PROPERTIES1,
    D2D1_DEVICE_CONTEXT_OPTIONS_NONE, D2D1_DIRECTIONALBLUR_PROP_ANGLE,
    D2D1_DIRECTIONALBLUR_PROP_STANDARD_DEVIATION, D2D1_EXTEND_MODE_CLAMP,
    D2D1_FACTORY_TYPE_SINGLE_THREADED, D2D1_INTERPOLATION_MODE_LINEAR, D2D1_PROPERTY_TYPE_FLOAT,
    D2D1CreateFactory, ID2D1Bitmap, ID2D1Bitmap1, ID2D1BitmapBrush1, ID2D1Device,
    ID2D1DeviceContext, ID2D1Effect, ID2D1Factory1, ID2D1Image, ID2D1PathGeometry,
    ID2D1SolidColorBrush,
};
use windows::Win32::Graphics::Direct3D::{
    D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP, D3D_FEATURE_LEVEL_11_0,
};
use windows::Win32::Graphics::Direct3D11::{
    D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION, D3D11CreateDevice, ID3D11Device,
};
use windows::Win32::Graphics::DirectComposition::{
    DCompositionCreateDevice, IDCompositionDevice, IDCompositionTarget, IDCompositionVisual,
};
use windows::Win32::Graphics::DirectWrite::{
    DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL,
    DWRITE_FONT_WEIGHT_BOLD, DWRITE_FONT_WEIGHT_MEDIUM, DWRITE_FONT_WEIGHT_NORMAL,
    DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_PARAGRAPH_ALIGNMENT_CENTER, DWRITE_TEXT_ALIGNMENT_CENTER,
    DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_TEXT_ALIGNMENT_TRAILING, DWRITE_TEXT_METRICS,
    DWRITE_TRIMMING, DWRITE_TRIMMING_GRANULARITY_CHARACTER, DWRITE_WORD_WRAPPING_NO_WRAP,
    DWriteCreateFactory, IDWriteFactory, IDWriteFontCollection, IDWriteTextFormat,
    IDWriteTextLayout,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_ALPHA_MODE_PREMULTIPLIED, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET, DXGI_PRESENT, DXGI_SCALING_STRETCH,
    DXGI_SWAP_CHAIN_DESC1, DXGI_SWAP_CHAIN_FLAG,
    DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
    DXGI_USAGE_RENDER_TARGET_OUTPUT, IDXGIDevice, IDXGIFactory2, IDXGISurface, IDXGISwapChain1,
    IDXGISwapChain2,
};
use windows::core::{HRESULT, Interface, PCWSTR, w};
use windows_numerics::Matrix3x2;

use std::cell::RefCell;
use std::collections::HashMap;

use crate::cache::{
    BoundedGeometryCache, BoundedTextLayoutCache, ClockGlyphWidths, CoverRevisionTracker,
    SQUIRCLE_CACHE_CAPACITY, TEXT_LAYOUT_CACHE_CAPACITY, TEXT_MEASURE_MAX_HEIGHT,
    TEXT_MEASURE_MAX_WIDTH, TextFormatId,
};
use crate::fly_in_overlay::FlyInOverlaySurface;
use crate::{IslandFrameState, RenderBackend, RenderError, ThumbnailPreview, d2d_draw};

/// GPU bitmap paired with its cached `ID2D1BitmapBrush1` for zero-allocation rounded drawing.
pub(crate) struct CachedBitmap {
    pub bitmap: ID2D1Bitmap1,
    pub brush: Option<ID2D1BitmapBrush1>,
}

/// Cached DirectWrite text layout paired with its precomputed layout metrics.
pub(crate) struct CachedTextLayout {
    pub layout: IDWriteTextLayout,
    pub metrics: DWRITE_TEXT_METRICS,
}

pub(crate) fn create_cached_text_layout(
    dwrite: &IDWriteFactory,
    format: &IDWriteTextFormat,
    utf16_scratch: &mut Vec<u16>,
    text: &str,
    max_width: f32,
    max_height: f32,
) -> Result<CachedTextLayout, windows::core::Error> {
    utf16_scratch.clear();
    utf16_scratch.extend(text.encode_utf16());
    let layout = unsafe { dwrite.CreateTextLayout(utf16_scratch, format, max_width, max_height) }?;
    let mut metrics = DWRITE_TEXT_METRICS::default();
    unsafe { layout.GetMetrics(&mut metrics) }?;
    Ok(CachedTextLayout { layout, metrics })
}

pub struct TextFormats {
    pub title: IDWriteTextFormat,
    pub subtitle: IDWriteTextFormat,
    pub glyph: IDWriteTextFormat,
    pub glyph_small: IDWriteTextFormat,
    pub toolbar_glyph: IDWriteTextFormat,
    pub clock_big: IDWriteTextFormat,
    pub badge: IDWriteTextFormat,
    pub caption: IDWriteTextFormat,
    pub caption_left: IDWriteTextFormat,
    pub caption_small: IDWriteTextFormat,
    pub metric_value: IDWriteTextFormat,
}

impl TextFormats {
    pub fn get(&self, id: TextFormatId) -> &IDWriteTextFormat {
        match id {
            TextFormatId::Title => &self.title,
            TextFormatId::Subtitle => &self.subtitle,
            TextFormatId::Glyph => &self.glyph,
            TextFormatId::GlyphSmall => &self.glyph_small,
            TextFormatId::ToolbarGlyph => &self.toolbar_glyph,
            TextFormatId::ClockBig => &self.clock_big,
            TextFormatId::Badge => &self.badge,
            TextFormatId::Caption => &self.caption,
            TextFormatId::CaptionLeft => &self.caption_left,
            TextFormatId::CaptionSmall => &self.caption_small,
            TextFormatId::MetricValue => &self.metric_value,
        }
    }
}

/// Hardware-accelerated D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition renderer.
pub struct DCompRenderer {
    d3d_device: ID3D11Device,
    dxgi_factory: IDXGIFactory2,
    swap_chain: IDXGISwapChain1,
    swap_chain_flags: DXGI_SWAP_CHAIN_FLAG,
    frame_latency_handle: Option<HANDLE>,
    dcomp_device: IDCompositionDevice,
    _dcomp_target: IDCompositionTarget,
    _dcomp_visual: IDCompositionVisual,
    pub d2d_factory: ID2D1Factory1,
    d2d_device: ID2D1Device,
    pub d2d_ctx: ID2D1DeviceContext,
    brush: ID2D1SolidColorBrush,
    target_bitmap: Option<ID2D1Bitmap1>,
    squircle_cache: BoundedGeometryCache<ID2D1PathGeometry>,
    text_layout_cache: RefCell<BoundedTextLayoutCache<CachedTextLayout>>,
    utf16_scratch: RefCell<Vec<u16>>,
    clock_widths: ClockGlyphWidths,
    cached_thumb_rev: u64,
    cached_thumb: Option<CachedBitmap>,
    cover_tracker: CoverRevisionTracker,
    cached_cover: Option<CachedBitmap>,
    cached_blurred_cover_bitmap: Option<ID2D1Bitmap1>,
    gallery_thumb_bitmaps: HashMap<u64, CachedBitmap>,
    cached_blur_effect: Option<ID2D1Effect>,
    pub dwrite: IDWriteFactory,
    pub formats: TextFormats,
    width_px: u32,
    height_px: u32,
    effective_dpi: f32,
}

impl DCompRenderer {
    pub fn new(
        hwnd: HWND,
        width_px: u32,
        height_px: u32,
        effective_dpi: f32,
    ) -> Result<Self, RenderError> {
        let width = width_px.max(1);
        let height = height_px.max(1);
        let dpi = if effective_dpi.is_finite() {
            effective_dpi.max(48.0)
        } else {
            96.0
        };

        let d3d_device = create_d3d_device()?;
        let dxgi_device: IDXGIDevice = d3d_device
            .cast()
            .map_err(|e| RenderError::Api(format!("cast IDXGIDevice: {e}")))?;
        let adapter = unsafe { dxgi_device.GetAdapter() }
            .map_err(|e| RenderError::Api(format!("GetAdapter: {e}")))?;
        let dxgi_factory: IDXGIFactory2 = unsafe { adapter.GetParent() }
            .map_err(|e| RenderError::Api(format!("GetParent IDXGIFactory2: {e}")))?;

        let mut swap_chain_flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
        let sc_desc = DXGI_SWAP_CHAIN_DESC1 {
            Width: width,
            Height: height,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            Stereo: false.into(),
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            BufferUsage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount: 3,
            Scaling: DXGI_SCALING_STRETCH,
            SwapEffect: DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode: DXGI_ALPHA_MODE_PREMULTIPLIED,
            Flags: swap_chain_flags.0 as u32,
        };

        let swap_chain = match unsafe {
            dxgi_factory.CreateSwapChainForComposition(&d3d_device, &sc_desc, None)
        } {
            Ok(sc) => sc,
            Err(_) => {
                swap_chain_flags = DXGI_SWAP_CHAIN_FLAG(0);
                let fallback_desc = DXGI_SWAP_CHAIN_DESC1 {
                    Flags: 0,
                    ..sc_desc
                };
                unsafe {
                    dxgi_factory.CreateSwapChainForComposition(&d3d_device, &fallback_desc, None)
                }
                .map_err(|e| RenderError::Api(format!("CreateSwapChainForComposition: {e}")))?
            }
        };

        let frame_latency_handle = if swap_chain_flags
            == DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT
            && let Ok(sc2) = swap_chain.cast::<IDXGISwapChain2>()
        {
            let _ = unsafe { sc2.SetMaximumFrameLatency(2) };
            let h = unsafe { sc2.GetFrameLatencyWaitableObject() };
            if h.is_invalid() { None } else { Some(h) }
        } else {
            None
        };

        let dcomp_device: IDCompositionDevice =
            unsafe { DCompositionCreateDevice(&dxgi_device) }
                .map_err(|e| RenderError::Api(format!("DCompositionCreateDevice: {e}")))?;
        let dcomp_target = unsafe { dcomp_device.CreateTargetForHwnd(hwnd, true) }
            .map_err(|e| RenderError::Api(format!("CreateTargetForHwnd: {e}")))?;
        let dcomp_visual = unsafe { dcomp_device.CreateVisual() }
            .map_err(|e| RenderError::Api(format!("CreateVisual: {e}")))?;

        unsafe { dcomp_visual.SetContent(&swap_chain) }
            .map_err(|e| RenderError::Api(format!("SetContent: {e}")))?;
        unsafe { dcomp_target.SetRoot(&dcomp_visual) }
            .map_err(|e| RenderError::Api(format!("SetRoot: {e}")))?;
        unsafe { dcomp_device.Commit() }
            .map_err(|e| RenderError::Api(format!("dcomp Commit: {e}")))?;

        let d2d_factory: ID2D1Factory1 =
            unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                .map_err(|e| RenderError::Api(format!("D2D1CreateFactory: {e}")))?;
        let d2d_device = unsafe { d2d_factory.CreateDevice(&dxgi_device) }
            .map_err(|e| RenderError::Api(format!("CreateDevice: {e}")))?;
        let d2d_ctx = unsafe { d2d_device.CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE) }
            .map_err(|e| RenderError::Api(format!("CreateDeviceContext: {e}")))?;
        unsafe { d2d_ctx.SetDpi(dpi, dpi) };

        let init_color = D2D1_COLOR_F {
            r: 0.0,
            g: 0.0,
            b: 0.0,
            a: 1.0,
        };
        let brush = unsafe { d2d_ctx.CreateSolidColorBrush(&init_color, None) }
            .map_err(|e| RenderError::Api(format!("CreateSolidColorBrush: {e}")))?;

        let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
            .map_err(|e| RenderError::Api(format!("DWriteCreateFactory: {e}")))?;
        let formats = create_text_formats(&dwrite)?;
        let mut utf16_scratch = Vec::with_capacity(64);
        let clock_widths = precompute_clock_widths(&dwrite, &formats.title, &mut utf16_scratch);

        let cached_blur_effect = unsafe { d2d_ctx.CreateEffect(&CLSID_D2D1DirectionalBlur) }.ok();
        let mut renderer = Self {
            d3d_device,
            dxgi_factory,
            swap_chain,
            swap_chain_flags,
            frame_latency_handle,
            dcomp_device,
            _dcomp_target: dcomp_target,
            _dcomp_visual: dcomp_visual,
            d2d_factory,
            d2d_device,
            d2d_ctx,
            brush,
            target_bitmap: None,
            squircle_cache: BoundedGeometryCache::new(SQUIRCLE_CACHE_CAPACITY),
            text_layout_cache: RefCell::new(BoundedTextLayoutCache::new(
                TEXT_LAYOUT_CACHE_CAPACITY,
            )),
            utf16_scratch: RefCell::new(utf16_scratch),
            clock_widths,
            cached_thumb_rev: 0,
            cached_thumb: None,
            cover_tracker: CoverRevisionTracker::default(),
            cached_cover: None,
            cached_blurred_cover_bitmap: None,
            gallery_thumb_bitmaps: HashMap::new(),
            cached_blur_effect,
            dwrite,
            formats,
            width_px: width,
            height_px: height,
            effective_dpi: dpi,
        };
        renderer.bind_swapchain_target()?;
        Ok(renderer)
    }

    pub fn frame_waitable_handle(&self) -> Option<HANDLE> {
        self.frame_latency_handle
    }

    /// Creates a transient monitor-sized DirectComposition surface for S-curve fly-in animations
    /// reusing the existing GPU devices (<2ms creation, zero extra D3D11/D2D1 device overhead).
    pub fn create_fly_in_surface(
        &self,
        hwnd: HWND,
        width_px: u32,
        height_px: u32,
        dpi: f32,
        thumb: Option<&ThumbnailPreview>,
    ) -> Result<FlyInOverlaySurface, RenderError> {
        FlyInOverlaySurface::new(
            hwnd,
            width_px,
            height_px,
            dpi,
            &self.d3d_device,
            &self.dxgi_factory,
            &self.dcomp_device,
            &self.d2d_factory,
            &self.d2d_device,
            thumb,
        )
    }

    pub fn measure_text_width(&self, text: &str, format: &IDWriteTextFormat) -> f64 {
        if text.is_empty() {
            return 0.0;
        }
        let mut scratch = self.utf16_scratch.borrow_mut();
        match create_cached_text_layout(
            &self.dwrite,
            format,
            &mut scratch,
            text,
            TEXT_MEASURE_MAX_WIDTH,
            TEXT_MEASURE_MAX_HEIGHT,
        ) {
            Ok(cached) => cached.metrics.widthIncludingTrailingWhitespace.ceil() as f64,
            Err(_) => (text.chars().count() as f64) * 9.0,
        }
    }

    fn measure_text_width_cached(&self, text: &str, format_id: TextFormatId) -> f64 {
        if text.is_empty() {
            return 0.0;
        }
        let mut cache = self.text_layout_cache.borrow_mut();
        let mut scratch = self.utf16_scratch.borrow_mut();
        let format = self.formats.get(format_id);
        match cache.with_or_try_insert(
            format_id,
            TEXT_MEASURE_MAX_WIDTH,
            TEXT_MEASURE_MAX_HEIGHT,
            text,
            |w, h| create_cached_text_layout(&self.dwrite, format, &mut scratch, text, w, h),
            |cached| cached.metrics.widthIncludingTrailingWhitespace.ceil() as f64,
        ) {
            Ok(width) => width,
            Err(_) => (text.chars().count() as f64) * 9.0,
        }
    }

    /// Computes dynamic pill width (DIP) in `[PILL_MIN_WIDTH, PILL_MAX_WIDTH]` using DirectWrite metrics.
    pub fn measure_pill_width(&self, main: &IslandActivity, rolling_time: Option<&str>) -> f64 {
        let mut w = 36.0; // left + right capsule padding
        if main.provider_id == "clock"
            && let Some(time_text) = rolling_time
        {
            w += self.measure_text_width_cached(time_text, TextFormatId::Title) + 12.0;
            if let Some(sub) = main.subtitle.as_deref().filter(|s| !s.is_empty()) {
                w += 10.0 + self.measure_text_width_cached(sub, TextFormatId::Subtitle);
            }
            return w.clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH);
        }

        if main.provider_id == "screenshot" {
            w += 42.0;
        } else if main.provider_id == "media" {
            w += 72.0; // cover thumbnail + 8-bar FFT spectrum
        } else if !main.glyph.is_empty() {
            w += 26.0;
        }
        let label = match main.subtitle.as_deref().filter(|s| !s.is_empty()) {
            Some(sub) => format!("{}  ·  {}", main.title, sub),
            None => main.title.clone(),
        };
        w += self.measure_text_width_cached(&label, TextFormatId::Title);
        w.clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH)
    }

    /// Updates effective DPI, invalidating cached text layouts and recomputing clock glyph widths.
    pub fn set_dpi(&mut self, effective_dpi: f32) {
        let dpi = if effective_dpi.is_finite() {
            effective_dpi.max(48.0)
        } else {
            96.0
        };
        if (self.effective_dpi - dpi).abs() < 0.01 {
            return;
        }
        self.effective_dpi = dpi;
        unsafe { self.d2d_ctx.SetDpi(dpi, dpi) };
        self.text_layout_cache.get_mut().clear();
        self.clock_widths = precompute_clock_widths(
            &self.dwrite,
            &self.formats.title,
            self.utf16_scratch.get_mut(),
        );
    }

    fn clear_cached_resources(&mut self) {
        self.squircle_cache.clear();
        self.text_layout_cache.get_mut().clear();
        self.clock_widths = precompute_clock_widths(
            &self.dwrite,
            &self.formats.title,
            self.utf16_scratch.get_mut(),
        );
        self.cached_blurred_cover_bitmap = None;
        self.cover_tracker.invalidate_blur();
        if let Some(effect) = self.cached_blur_effect.as_ref() {
            unsafe { effect.SetInput(0, None, true) };
        }
        if let Some(thumb) = self.cached_thumb.as_mut() {
            thumb.brush = None;
        }
        if let Some(cover) = self.cached_cover.as_mut() {
            cover.brush = None;
        }
        for entry in self.gallery_thumb_bitmaps.values_mut() {
            entry.brush = None;
        }
    }

    fn sync_thumbnail(&mut self, thumb: Option<&ThumbnailPreview>) {
        let Some(t) = thumb else {
            self.cached_thumb = None;
            self.cached_thumb_rev = 0;
            return;
        };
        if self.cached_thumb_rev == t.revision
            && let Some(cached) = self.cached_thumb.as_mut()
        {
            if cached.brush.is_none() {
                cached.brush = create_bitmap_brush(&self.d2d_ctx, &cached.bitmap);
            }
            return;
        }
        let pitch = t.width.saturating_mul(4);
        let expected = (pitch as usize).saturating_mul(t.height as usize);
        if t.width == 0 || t.height == 0 || expected == 0 || t.bgra.len() < expected {
            self.cached_thumb = None;
            self.cached_thumb_rev = 0;
            return;
        }
        let props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: 96.0,
            dpiY: 96.0,
            bitmapOptions: D2D1_BITMAP_OPTIONS_NONE,
            ..Default::default()
        };
        let bmp = unsafe {
            self.d2d_ctx.CreateBitmap(
                D2D_SIZE_U {
                    width: t.width,
                    height: t.height,
                },
                Some(t.bgra.as_ptr().cast()),
                pitch,
                &props,
            )
        }
        .ok();
        self.cached_thumb = bmp.map(|bitmap| {
            let brush = create_bitmap_brush(&self.d2d_ctx, &bitmap);
            CachedBitmap { bitmap, brush }
        });
        self.cached_thumb_rev = t.revision;
    }

    fn sync_cover(&mut self, cover: Option<&ThumbnailPreview>) {
        let Some(t) = cover else {
            self.cached_cover = None;
            self.cached_blurred_cover_bitmap = None;
            self.cover_tracker.clear_all();
            if let Some(effect) = self.cached_blur_effect.as_ref() {
                unsafe { effect.SetInput(0, None, true) };
            }
            return;
        };
        let plan = self
            .cover_tracker
            .plan_sync(Some(t.revision), self.cached_blur_effect.is_some());
        if plan.upload_cover {
            let pitch = t.width.saturating_mul(4);
            let expected = (pitch as usize).saturating_mul(t.height as usize);
            if t.width == 0 || t.height == 0 || expected == 0 || t.bgra.len() < expected {
                self.cached_cover = None;
                self.cached_blurred_cover_bitmap = None;
                self.cover_tracker.clear_all();
                return;
            }
            let props = D2D1_BITMAP_PROPERTIES1 {
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX: 96.0,
                dpiY: 96.0,
                bitmapOptions: D2D1_BITMAP_OPTIONS_NONE,
                ..Default::default()
            };
            let bmp = unsafe {
                self.d2d_ctx.CreateBitmap(
                    D2D_SIZE_U {
                        width: t.width,
                        height: t.height,
                    },
                    Some(t.bgra.as_ptr().cast()),
                    pitch,
                    &props,
                )
            }
            .ok();
            self.cached_blurred_cover_bitmap = None;
            if let Some(bitmap) = bmp {
                let brush = create_bitmap_brush(&self.d2d_ctx, &bitmap);
                self.cached_cover = Some(CachedBitmap { bitmap, brush });
                self.cover_tracker.mark_cover_uploaded(t.revision);
            } else {
                self.cached_cover = None;
                self.cover_tracker.clear_all();
                return;
            }
        } else if let Some(cached) = self.cached_cover.as_mut()
            && cached.brush.is_none()
        {
            cached.brush = create_bitmap_brush(&self.d2d_ctx, &cached.bitmap);
        }

        if plan.bake_blur {
            self.bake_blurred_cover(t.revision);
        }
    }

    /// Pre-renders the horizontal directional blur (`std_dev = 16.0`, `angle = 0.0`) into a
    /// drawable `ID2D1Bitmap1` so steady-state media frames draw the backdrop directly without
    /// executing `ID2D1Effect` or pushing a nested layer.
    fn bake_blurred_cover(&mut self, revision: u64) {
        let (Some(effect), Some(cover)) =
            (self.cached_blur_effect.as_ref(), self.cached_cover.as_ref())
        else {
            self.cached_blurred_cover_bitmap = None;
            return;
        };
        let px_size = unsafe { cover.bitmap.GetPixelSize() };
        if px_size.width == 0 || px_size.height == 0 {
            self.cached_blurred_cover_bitmap = None;
            return;
        }
        let Ok(input_img): Result<ID2D1Image, _> = cover.bitmap.cast() else {
            self.cached_blurred_cover_bitmap = None;
            return;
        };
        unsafe {
            effect.SetInput(0, Some(&input_img), true);
            let std_dev: f32 = 16.0;
            let angle_deg: f32 = 0.0; // strictly horizontal blur pass
            let _ = effect.SetValue(
                D2D1_DIRECTIONALBLUR_PROP_STANDARD_DEVIATION.0 as u32,
                D2D1_PROPERTY_TYPE_FLOAT,
                &std_dev.to_ne_bytes(),
            );
            let _ = effect.SetValue(
                D2D1_DIRECTIONALBLUR_PROP_ANGLE.0 as u32,
                D2D1_PROPERTY_TYPE_FLOAT,
                &angle_deg.to_ne_bytes(),
            );
        }
        let Ok(output_img) = (unsafe { effect.GetOutput() }) else {
            self.cached_blurred_cover_bitmap = None;
            return;
        };

        let props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: 96.0,
            dpiY: 96.0,
            bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET,
            ..Default::default()
        };
        let Ok(blurred_bmp) = (unsafe { self.d2d_ctx.CreateBitmap(px_size, None, 0, &props) })
        else {
            self.cached_blurred_cover_bitmap = None;
            return;
        };

        let prev_target = unsafe { self.d2d_ctx.GetTarget() }.ok();
        let mut prev_dpi_x = self.effective_dpi;
        let mut prev_dpi_y = self.effective_dpi;
        let mut prev_xf = Matrix3x2::identity();
        let transparent = D2D1_COLOR_F {
            r: 0.0,
            g: 0.0,
            b: 0.0,
            a: 0.0,
        };

        let end_res = unsafe {
            self.d2d_ctx.GetDpi(&mut prev_dpi_x, &mut prev_dpi_y);
            self.d2d_ctx.GetTransform(&mut prev_xf);
            self.d2d_ctx.SetTarget(&blurred_bmp);
            self.d2d_ctx.SetDpi(96.0, 96.0);
            self.d2d_ctx.SetTransform(&Matrix3x2::identity());
            self.d2d_ctx.BeginDraw();
            self.d2d_ctx.Clear(Some(&transparent));
            self.d2d_ctx.DrawImage(
                &output_img,
                None,
                None,
                D2D1_INTERPOLATION_MODE_LINEAR,
                D2D1_COMPOSITE_MODE_SOURCE_OVER,
            );
            let res = self.d2d_ctx.EndDraw(None, None);
            self.d2d_ctx.SetTransform(&prev_xf);
            self.d2d_ctx.SetDpi(prev_dpi_x, prev_dpi_y);
            if let Some(target) = prev_target.as_ref() {
                self.d2d_ctx.SetTarget(target);
            } else if let Some(target) = self.target_bitmap.as_ref() {
                self.d2d_ctx.SetTarget(target);
            } else {
                self.d2d_ctx.SetTarget(None);
            }
            res
        };

        if end_res.is_ok() {
            self.cached_blurred_cover_bitmap = Some(blurred_bmp);
            self.cover_tracker.mark_blur_baked(revision);
        } else {
            self.cached_blurred_cover_bitmap = None;
        }
    }

    fn sync_gallery_thumbs(&mut self, gallery: Option<&crate::ScreenshotGalleryView>) {
        let Some(g) = gallery else {
            if self.gallery_thumb_bitmaps.len() > 8 {
                self.gallery_thumb_bitmaps.clear();
            }
            return;
        };
        let mut keep = Vec::with_capacity(g.items.len());
        for item in &g.items {
            if let Some(t) = &item.thumb {
                keep.push(t.revision);
                if let Some(existing) = self.gallery_thumb_bitmaps.get_mut(&t.revision) {
                    if existing.brush.is_none() {
                        existing.brush = create_bitmap_brush(&self.d2d_ctx, &existing.bitmap);
                    }
                    continue;
                }
                let pitch = t.width.saturating_mul(4);
                let expected = (pitch as usize).saturating_mul(t.height as usize);
                if t.width == 0 || t.height == 0 || expected == 0 || t.bgra.len() < expected {
                    continue;
                }
                let props = D2D1_BITMAP_PROPERTIES1 {
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                    bitmapOptions: D2D1_BITMAP_OPTIONS_NONE,
                    ..Default::default()
                };
                if let Ok(bitmap) = unsafe {
                    self.d2d_ctx.CreateBitmap(
                        D2D_SIZE_U {
                            width: t.width,
                            height: t.height,
                        },
                        Some(t.bgra.as_ptr().cast()),
                        pitch,
                        &props,
                    )
                } {
                    let brush = create_bitmap_brush(&self.d2d_ctx, &bitmap);
                    self.gallery_thumb_bitmaps
                        .insert(t.revision, CachedBitmap { bitmap, brush });
                }
            }
        }
        if self.gallery_thumb_bitmaps.len() > 12 {
            self.gallery_thumb_bitmaps.retain(|k, _| keep.contains(k));
        }
    }

    fn bind_swapchain_target(&mut self) -> Result<(), RenderError> {
        let surface: IDXGISurface = unsafe { self.swap_chain.GetBuffer(0) }
            .map_err(|e| map_dxgi_err("GetBuffer(0)", e.code(), &e.to_string()))?;
        let props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: self.effective_dpi,
            dpiY: self.effective_dpi,
            bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            ..Default::default()
        };
        let bitmap = unsafe {
            self.d2d_ctx
                .CreateBitmapFromDxgiSurface(&surface, Some(&props))
        }
        .map_err(|e| map_dxgi_err("CreateBitmapFromDxgiSurface", e.code(), &e.to_string()))?;
        unsafe { self.d2d_ctx.SetTarget(&bitmap) };
        self.target_bitmap = Some(bitmap);
        Ok(())
    }
}

impl Drop for DCompRenderer {
    fn drop(&mut self) {
        if let Some(handle) = self.frame_latency_handle.take()
            && !handle.is_invalid()
        {
            let _ = unsafe { CloseHandle(handle) };
        }
    }
}

impl RenderBackend for DCompRenderer {
    type Error = RenderError;

    fn render_frame(&mut self, state: &IslandFrameState) -> Result<(), Self::Error> {
        if self.target_bitmap.is_none() {
            self.bind_swapchain_target()?;
        }
        self.sync_thumbnail(state.screenshot_thumbnail.as_ref());
        self.sync_cover(state.media_view.as_ref().and_then(|m| m.cover.as_ref()));
        self.sync_gallery_thumbs(state.screenshot_gallery_view.as_ref());

        unsafe { self.d2d_ctx.BeginDraw() };
        let mut text_ctx = d2d_draw::TextDrawContext {
            dwrite: &self.dwrite,
            formats: &self.formats,
            cache: self.text_layout_cache.get_mut(),
            utf16_scratch: self.utf16_scratch.get_mut(),
            clock_widths: &self.clock_widths,
        };
        let draw_res = d2d_draw::draw_island(
            &self.d2d_factory,
            &self.d2d_ctx,
            &self.brush,
            &mut text_ctx,
            state,
            &mut self.squircle_cache,
            self.cached_thumb.as_ref(),
            self.cached_cover.as_ref(),
            self.cached_blurred_cover_bitmap.as_ref(),
            &self.gallery_thumb_bitmaps,
        );
        // Always pair BeginDraw() with EndDraw() even if drawing returned an error.
        let end_res = unsafe { self.d2d_ctx.EndDraw(None, None) }
            .map_err(|e| map_dxgi_err("EndDraw", e.code(), &e.to_string()));

        if let Err(err) = draw_res {
            if matches!(err, RenderError::DeviceLost(_)) {
                self.clear_cached_resources();
            }
            return Err(err);
        }
        if let Err(err) = end_res {
            if matches!(err, RenderError::DeviceLost(_)) {
                self.clear_cached_resources();
            }
            return Err(err);
        }

        let hr = unsafe { self.swap_chain.Present(1, DXGI_PRESENT(0)) };
        if hr.is_err() {
            let err = map_dxgi_err("Present", hr, &format!("{hr:?}"));
            if matches!(err, RenderError::DeviceLost(_)) {
                self.clear_cached_resources();
            }
            return Err(err);
        }
        if let Err(e) = unsafe { self.dcomp_device.Commit() } {
            let err = map_dxgi_err("dcomp Commit", e.code(), &e.to_string());
            if matches!(err, RenderError::DeviceLost(_)) {
                self.clear_cached_resources();
            }
            return Err(err);
        }
        Ok(())
    }

    fn resize(
        &mut self,
        width_px: u32,
        height_px: u32,
        effective_dpi: f32,
    ) -> Result<(), Self::Error> {
        let width = width_px.max(1);
        let height = height_px.max(1);
        let dpi = if effective_dpi.is_finite() {
            effective_dpi.max(48.0)
        } else {
            96.0
        };

        if self.width_px == width
            && self.height_px == height
            && (self.effective_dpi - dpi).abs() < 0.01
        {
            return Ok(());
        }

        unsafe { self.d2d_ctx.SetTarget(None) };
        self.target_bitmap = None;
        self.clear_cached_resources();
        let resize_res = unsafe {
            self.swap_chain.ResizeBuffers(
                3,
                width,
                height,
                DXGI_FORMAT_B8G8R8A8_UNORM,
                self.swap_chain_flags,
            )
        };
        if let Err(e) = resize_res {
            let err = map_dxgi_err("ResizeBuffers", e.code(), &e.to_string());
            if !matches!(err, RenderError::DeviceLost(_)) {
                let _ = self.bind_swapchain_target();
            }
            return Err(err);
        }

        let dpi_changed = (self.effective_dpi - dpi).abs() >= 0.01;
        self.width_px = width;
        self.height_px = height;
        self.effective_dpi = dpi;
        unsafe { self.d2d_ctx.SetDpi(dpi, dpi) };
        if dpi_changed {
            self.text_layout_cache.get_mut().clear();
            self.clock_widths = precompute_clock_widths(
                &self.dwrite,
                &self.formats.title,
                self.utf16_scratch.get_mut(),
            );
        }
        self.bind_swapchain_target()
    }
}

fn precompute_clock_widths(
    dwrite: &IDWriteFactory,
    title_format: &IDWriteTextFormat,
    utf16_scratch: &mut Vec<u16>,
) -> ClockGlyphWidths {
    let mut buf = [0u8; 4];
    ClockGlyphWidths::from_measured(|ch| {
        let s = ch.encode_utf8(&mut buf);
        match create_cached_text_layout(
            dwrite,
            title_format,
            utf16_scratch,
            s,
            TEXT_MEASURE_MAX_WIDTH,
            TEXT_MEASURE_MAX_HEIGHT,
        ) {
            Ok(cached) => cached.metrics.widthIncludingTrailingWhitespace.ceil(),
            Err(_) => 8.5,
        }
    })
}

pub(crate) fn create_bitmap_brush(
    ctx: &ID2D1DeviceContext,
    bitmap: &ID2D1Bitmap1,
) -> Option<ID2D1BitmapBrush1> {
    let base_bmp: ID2D1Bitmap = bitmap.cast().ok()?;
    let props = D2D1_BITMAP_BRUSH_PROPERTIES1 {
        extendModeX: D2D1_EXTEND_MODE_CLAMP,
        extendModeY: D2D1_EXTEND_MODE_CLAMP,
        interpolationMode: D2D1_INTERPOLATION_MODE_LINEAR,
    };
    unsafe { ctx.CreateBitmapBrush(Some(&base_bmp), Some(&props), None) }.ok()
}

fn is_device_lost_hr(hr: HRESULT) -> bool {
    hr == D2DERR_RECREATE_TARGET || hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET
}

fn map_dxgi_err(op: &str, hr: HRESULT, detail: &str) -> RenderError {
    if is_device_lost_hr(hr) {
        RenderError::DeviceLost(format!("{op}: {detail}"))
    } else {
        RenderError::Api(format!("{op}: {detail}"))
    }
}

fn create_d3d_device() -> Result<ID3D11Device, RenderError> {
    let mut device: Option<ID3D11Device> = None;
    let levels = [D3D_FEATURE_LEVEL_11_0];

    let hw = unsafe {
        D3D11CreateDevice(
            None,
            D3D_DRIVER_TYPE_HARDWARE,
            windows::Win32::Foundation::HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            Some(&levels),
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            None,
        )
    };
    if hw.is_ok()
        && let Some(dev) = device
    {
        return Ok(dev);
    }

    let mut warp_device: Option<ID3D11Device> = None;
    unsafe {
        D3D11CreateDevice(
            None,
            D3D_DRIVER_TYPE_WARP,
            windows::Win32::Foundation::HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            Some(&levels),
            D3D11_SDK_VERSION,
            Some(&mut warp_device),
            None,
            None,
        )
    }
    .map_err(|e| RenderError::Api(format!("D3D11CreateDevice (HW+WARP failed): {e}")))?;
    warp_device.ok_or_else(|| RenderError::Api("D3D11CreateDevice returned null".into()))
}

fn pick_available_font(
    collection: Option<&IDWriteFontCollection>,
    preferred: PCWSTR,
    fallback: PCWSTR,
) -> PCWSTR {
    if let Some(coll) = collection {
        let mut idx = 0u32;
        let mut exists = windows::core::BOOL(0);
        if unsafe { coll.FindFamilyName(preferred, &mut idx, &mut exists) }.is_ok()
            && exists.as_bool()
        {
            return preferred;
        }
    }
    fallback
}

fn create_text_formats(dwrite: &IDWriteFactory) -> Result<TextFormats, RenderError> {
    let mut sys_fonts: Option<IDWriteFontCollection> = None;
    let _ = unsafe { dwrite.GetSystemFontCollection(&mut sys_fonts, false) };

    let ui_font = pick_available_font(
        sys_fonts.as_ref(),
        w!("Segoe UI Variable Text"),
        w!("Segoe UI"),
    );
    let icon_font = pick_available_font(
        sys_fonts.as_ref(),
        w!("Segoe Fluent Icons"),
        w!("Segoe MDL2 Assets"),
    );

    let make = |family,
                weight,
                size,
                halign,
                valign,
                single_line: bool|
     -> Result<IDWriteTextFormat, RenderError> {
        let fmt = unsafe {
            dwrite.CreateTextFormat(
                family,
                None,
                weight,
                DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL,
                size,
                w!(""),
            )
        }
        .map_err(|e| RenderError::Api(format!("CreateTextFormat: {e}")))?;
        let _ = unsafe { fmt.SetTextAlignment(halign) };
        let _ = unsafe { fmt.SetParagraphAlignment(valign) };
        if single_line {
            let _ = unsafe { fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP) };
            let trimming = DWRITE_TRIMMING {
                granularity: DWRITE_TRIMMING_GRANULARITY_CHARACTER,
                delimiter: 0,
                delimiterCount: 0,
            };
            if let Ok(ellipsis) = unsafe { dwrite.CreateEllipsisTrimmingSign(&fmt) } {
                let _ = unsafe { fmt.SetTrimming(&trimming, &ellipsis) };
            }
        }
        Ok(fmt)
    };

    Ok(TextFormats {
        title: make(
            ui_font,
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            14.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        subtitle: make(
            ui_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            12.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        glyph: make(
            icon_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            15.0,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            false,
        )?,
        glyph_small: make(
            icon_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            11.5,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            false,
        )?,
        toolbar_glyph: make(
            icon_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            15.2,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            false,
        )?,
        clock_big: make(
            ui_font,
            DWRITE_FONT_WEIGHT_BOLD,
            34.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        badge: make(
            ui_font,
            DWRITE_FONT_WEIGHT_MEDIUM,
            12.0,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        caption: make(
            ui_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            12.5,
            DWRITE_TEXT_ALIGNMENT_TRAILING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        caption_left: make(
            ui_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            12.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        caption_small: make(
            ui_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            10.5,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
        metric_value: make(
            ui_font,
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            12.5,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            true,
        )?,
    })
}
