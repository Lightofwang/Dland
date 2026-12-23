//! DirectComposition swap-chain host for premultiplied 240fps+ transparent rendering.

use windows::Win32::Foundation::HWND;
use windows::Win32::Graphics::Direct2D::Common::{
    D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_PIXEL_FORMAT,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1_BITMAP_OPTIONS_CANNOT_DRAW, D2D1_BITMAP_OPTIONS_TARGET, D2D1_BITMAP_PROPERTIES1,
    D2D1_DEVICE_CONTEXT_OPTIONS_NONE, D2D1_FACTORY_TYPE_SINGLE_THREADED, D2D1CreateFactory,
    ID2D1Bitmap1, ID2D1Device, ID2D1DeviceContext, ID2D1Factory1,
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
    DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_TEXT_ALIGNMENT_TRAILING, DWriteCreateFactory,
    IDWriteFactory, IDWriteTextFormat,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_ALPHA_MODE_PREMULTIPLIED, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    DXGI_PRESENT, DXGI_SCALING_STRETCH, DXGI_SWAP_CHAIN_DESC1, DXGI_SWAP_CHAIN_FLAG,
    DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL, DXGI_USAGE_RENDER_TARGET_OUTPUT, IDXGIDevice, IDXGIFactory2,
    IDXGISurface, IDXGISwapChain1,
};
use windows::core::{Interface, w};

use crate::{IslandFrameState, RenderBackend, RenderError, d2d_draw};

pub struct TextFormats {
    pub title: IDWriteTextFormat,
    pub subtitle: IDWriteTextFormat,
    pub glyph: IDWriteTextFormat,
    pub toolbar_glyph: IDWriteTextFormat,
    pub clock_big: IDWriteTextFormat,
    pub badge: IDWriteTextFormat,
    pub caption: IDWriteTextFormat,
}

/// Hardware-accelerated D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition renderer.
pub struct DCompRenderer {
    _d3d_device: ID3D11Device,
    _dxgi_factory: IDXGIFactory2,
    swap_chain: IDXGISwapChain1,
    dcomp_device: IDCompositionDevice,
    _dcomp_target: IDCompositionTarget,
    _dcomp_visual: IDCompositionVisual,
    pub d2d_factory: ID2D1Factory1,
    _d2d_device: ID2D1Device,
    pub d2d_ctx: ID2D1DeviceContext,
    target_bitmap: Option<ID2D1Bitmap1>,
    pub dwrite: IDWriteFactory,
    pub formats: TextFormats,
    width_px: u32,
    height_px: u32,
    dpi: u32,
}

impl DCompRenderer {
    pub fn new(hwnd: HWND, width_px: u32, height_px: u32, dpi: u32) -> Result<Self, RenderError> {
        let width = width_px.max(1);
        let height = height_px.max(1);
        let effective_dpi = if dpi == 0 { 96 } else { dpi };

        let d3d_device = create_d3d_device()?;
        let dxgi_device: IDXGIDevice = d3d_device
            .cast()
            .map_err(|e| RenderError::Api(format!("cast IDXGIDevice: {e}")))?;
        let adapter = unsafe { dxgi_device.GetAdapter() }
            .map_err(|e| RenderError::Api(format!("GetAdapter: {e}")))?;
        let dxgi_factory: IDXGIFactory2 = unsafe { adapter.GetParent() }
            .map_err(|e| RenderError::Api(format!("GetParent IDXGIFactory2: {e}")))?;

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
            BufferCount: 2,
            Scaling: DXGI_SCALING_STRETCH,
            SwapEffect: DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode: DXGI_ALPHA_MODE_PREMULTIPLIED,
            Flags: 0,
        };

        let swap_chain =
            unsafe { dxgi_factory.CreateSwapChainForComposition(&d3d_device, &sc_desc, None) }
                .map_err(|e| RenderError::Api(format!("CreateSwapChainForComposition: {e}")))?;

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
        unsafe { d2d_ctx.SetDpi(effective_dpi as f32, effective_dpi as f32) };

        let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
            .map_err(|e| RenderError::Api(format!("DWriteCreateFactory: {e}")))?;
        let formats = create_text_formats(&dwrite)?;

        let mut renderer = Self {
            _d3d_device: d3d_device,
            _dxgi_factory: dxgi_factory,
            swap_chain,
            dcomp_device,
            _dcomp_target: dcomp_target,
            _dcomp_visual: dcomp_visual,
            d2d_factory,
            _d2d_device: d2d_device,
            d2d_ctx,
            target_bitmap: None,
            dwrite,
            formats,
            width_px: width,
            height_px: height,
            dpi: effective_dpi,
        };
        renderer.bind_swapchain_target()?;
        Ok(renderer)
    }

    fn bind_swapchain_target(&mut self) -> Result<(), RenderError> {
        let surface: IDXGISurface = unsafe { self.swap_chain.GetBuffer(0) }
            .map_err(|e| RenderError::Api(format!("GetBuffer(0): {e}")))?;
        let props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: self.dpi as f32,
            dpiY: self.dpi as f32,
            bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            ..Default::default()
        };
        let bitmap = unsafe {
            self.d2d_ctx
                .CreateBitmapFromDxgiSurface(&surface, Some(&props))
        }
        .map_err(|e| RenderError::Api(format!("CreateBitmapFromDxgiSurface: {e}")))?;
        unsafe { self.d2d_ctx.SetTarget(&bitmap) };
        self.target_bitmap = Some(bitmap);
        Ok(())
    }
}

impl RenderBackend for DCompRenderer {
    type Error = RenderError;

    fn render_frame(&mut self, state: &IslandFrameState) -> Result<(), Self::Error> {
        unsafe { self.d2d_ctx.BeginDraw() };
        d2d_draw::draw_island(&self.d2d_factory, &self.d2d_ctx, &self.formats, state)?;
        unsafe { self.d2d_ctx.EndDraw(None, None) }
            .map_err(|e| RenderError::Api(format!("EndDraw: {e}")))?;
        let hr = unsafe { self.swap_chain.Present(1, DXGI_PRESENT(0)) };
        if hr.is_err() {
            return Err(RenderError::Api(format!("Present failed: {hr:?}")));
        }
        let _ = unsafe { self.dcomp_device.Commit() };
        Ok(())
    }

    fn resize(&mut self, width_px: u32, height_px: u32, dpi: u32) -> Result<(), Self::Error> {
        let width = width_px.max(1);
        let height = height_px.max(1);
        let effective_dpi = if dpi == 0 { 96 } else { dpi };

        if self.width_px == width && self.height_px == height && self.dpi == effective_dpi {
            return Ok(());
        }

        unsafe { self.d2d_ctx.SetTarget(None) };
        self.target_bitmap = None;
        unsafe {
            self.swap_chain.ResizeBuffers(
                2,
                width,
                height,
                DXGI_FORMAT_B8G8R8A8_UNORM,
                DXGI_SWAP_CHAIN_FLAG(0),
            )
        }
        .map_err(|e| RenderError::Api(format!("ResizeBuffers: {e}")))?;

        self.width_px = width;
        self.height_px = height;
        self.dpi = effective_dpi;
        unsafe {
            self.d2d_ctx
                .SetDpi(effective_dpi as f32, effective_dpi as f32)
        };
        self.bind_swapchain_target()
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

fn create_text_formats(dwrite: &IDWriteFactory) -> Result<TextFormats, RenderError> {
    let make = |family, weight, size, halign, valign| -> Result<IDWriteTextFormat, RenderError> {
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
        Ok(fmt)
    };

    let ui_font = w!("Segoe UI Variable Text");
    let icon_font = w!("Segoe Fluent Icons");

    Ok(TextFormats {
        title: make(
            ui_font,
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            14.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
        subtitle: make(
            ui_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            12.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
        glyph: make(
            icon_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            15.0,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
        toolbar_glyph: make(
            icon_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            15.2,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
        clock_big: make(
            ui_font,
            DWRITE_FONT_WEIGHT_BOLD,
            34.0,
            DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
        badge: make(
            ui_font,
            DWRITE_FONT_WEIGHT_MEDIUM,
            12.0,
            DWRITE_TEXT_ALIGNMENT_CENTER,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
        caption: make(
            ui_font,
            DWRITE_FONT_WEIGHT_NORMAL,
            12.5,
            DWRITE_TEXT_ALIGNMENT_TRAILING,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        )?,
    })
}
