//! DirectComposition swap-chain host for premultiplied 240fps+ transparent rendering.

use dland_core::activity::IslandActivity;
use dland_core::island_state::{PILL_MAX_WIDTH, PILL_MIN_WIDTH};
use windows::Win32::Foundation::{CloseHandle, D2DERR_RECREATE_TARGET, HANDLE, HWND};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_SIZE_U, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_PIXEL_FORMAT,
};
use windows::Win32::Graphics::Direct2D::{
    CLSID_D2D1DirectionalBlur, D2D1_BITMAP_OPTIONS_CANNOT_DRAW, D2D1_BITMAP_OPTIONS_NONE,
    D2D1_BITMAP_OPTIONS_TARGET, D2D1_BITMAP_PROPERTIES1, D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
    D2D1_FACTORY_TYPE_SINGLE_THREADED, D2D1CreateFactory, ID2D1Bitmap1, ID2D1Device,
    ID2D1DeviceContext, ID2D1Effect, ID2D1Factory1, ID2D1SolidColorBrush,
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

use std::collections::HashMap;

use crate::fly_in_overlay::FlyInOverlaySurface;
use crate::{IslandFrameState, RenderBackend, RenderError, ThumbnailPreview, d2d_draw};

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
    cached_thumb_rev: u64,
    cached_thumb_bitmap: Option<ID2D1Bitmap1>,
    cached_cover_rev: u64,
    cached_cover_bitmap: Option<ID2D1Bitmap1>,
    gallery_thumb_bitmaps: HashMap<u64, ID2D1Bitmap1>,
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
            cached_thumb_rev: 0,
            cached_thumb_bitmap: None,
            cached_cover_rev: 0,
            cached_cover_bitmap: None,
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
        let utf16: Vec<u16> = text.encode_utf16().collect();
        let Ok(layout) = (unsafe { self.dwrite.CreateTextLayout(&utf16, format, 4096.0, 64.0) })
        else {
            return (text.chars().count() as f64) * 9.0;
        };
        let mut metrics = DWRITE_TEXT_METRICS::default();
        if unsafe { layout.GetMetrics(&mut metrics) }.is_ok() {
            metrics.widthIncludingTrailingWhitespace.ceil() as f64
        } else {
            (text.chars().count() as f64) * 9.0
        }
    }

    /// Computes dynamic pill width (DIP) in `[PILL_MIN_WIDTH, PILL_MAX_WIDTH]` using DirectWrite metrics.
    pub fn measure_pill_width(&self, main: &IslandActivity, rolling_time: Option<&str>) -> f64 {
        let mut w = 36.0; // left + right capsule padding
        if main.provider_id == "clock"
            && let Some(time_text) = rolling_time
        {
            w += self.measure_text_width(time_text, &self.formats.title) + 12.0;
            if let Some(sub) = main.subtitle.as_deref().filter(|s| !s.is_empty()) {
                w += 10.0 + self.measure_text_width(sub, &self.formats.subtitle);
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
        w += self.measure_text_width(&label, &self.formats.title);
        w.clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH)
    }

    fn sync_thumbnail(&mut self, thumb: Option<&ThumbnailPreview>) {
        let Some(t) = thumb else {
            self.cached_thumb_bitmap = None;
            self.cached_thumb_rev = 0;
            return;
        };
        if self.cached_thumb_rev == t.revision && self.cached_thumb_bitmap.is_some() {
            return;
        }
        let pitch = t.width.saturating_mul(4);
        let expected = (pitch as usize).saturating_mul(t.height as usize);
        if t.width == 0 || t.height == 0 || expected == 0 || t.bgra.len() < expected {
            self.cached_thumb_bitmap = None;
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
        self.cached_thumb_bitmap = bmp;
        self.cached_thumb_rev = t.revision;
    }

    fn sync_cover(&mut self, cover: Option<&ThumbnailPreview>) {
        let Some(t) = cover else {
            self.cached_cover_bitmap = None;
            self.cached_cover_rev = 0;
            return;
        };
        if self.cached_cover_rev == t.revision && self.cached_cover_bitmap.is_some() {
            return;
        }
        let pitch = t.width.saturating_mul(4);
        let expected = (pitch as usize).saturating_mul(t.height as usize);
        if t.width == 0 || t.height == 0 || expected == 0 || t.bgra.len() < expected {
            self.cached_cover_bitmap = None;
            self.cached_cover_rev = 0;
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
        self.cached_cover_bitmap = bmp;
        self.cached_cover_rev = t.revision;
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
                if self.gallery_thumb_bitmaps.contains_key(&t.revision) {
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
                if let Ok(bmp) = unsafe {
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
                    self.gallery_thumb_bitmaps.insert(t.revision, bmp);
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
        let draw_res = d2d_draw::draw_island(
            &self.d2d_factory,
            &self.d2d_ctx,
            &self.brush,
            &self.dwrite,
            &self.formats,
            state,
            self.cached_thumb_bitmap.as_ref(),
            self.cached_cover_bitmap.as_ref(),
            &self.gallery_thumb_bitmaps,
            self.cached_blur_effect.as_ref(),
        );
        // Always pair BeginDraw() with EndDraw() even if drawing returned an error.
        let end_res = unsafe { self.d2d_ctx.EndDraw(None, None) }
            .map_err(|e| map_dxgi_err("EndDraw", e.code(), &e.to_string()));

        draw_res?;
        end_res?;

        let hr = unsafe { self.swap_chain.Present(1, DXGI_PRESENT(0)) };
        if hr.is_err() {
            return Err(map_dxgi_err("Present", hr, &format!("{hr:?}")));
        }
        if let Err(e) = unsafe { self.dcomp_device.Commit() } {
            return Err(map_dxgi_err("dcomp Commit", e.code(), &e.to_string()));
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

        self.width_px = width;
        self.height_px = height;
        self.effective_dpi = dpi;
        unsafe { self.d2d_ctx.SetDpi(dpi, dpi) };
        self.bind_swapchain_target()
    }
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
    })
}
