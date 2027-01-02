//! GPU-accelerated DirectComposition + Direct2D 1.1 monitor overlay rendering the
//! sweeping S-curve fly-in animation for screenshots and copied clipboard text.
//!
//! Shares the primary `DCompRenderer`'s D3D11 / DXGI / DComp / D2D1 / DirectWrite devices
//! so creating the transient overlay takes <2ms and releases 100% of swapchain VRAM once
//! the ~0.58s flight finishes.

use dland_core::annotation::Rgba;
use dland_core::fly_in::{FlyInFrame, FlyInKind};
use windows::Win32::Foundation::{HWND, RECT};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_RECT_F, D2D_SIZE_U, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_PIXEL_FORMAT,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1_BITMAP_OPTIONS_CANNOT_DRAW, D2D1_BITMAP_OPTIONS_NONE, D2D1_BITMAP_OPTIONS_TARGET,
    D2D1_BITMAP_PROPERTIES1, D2D1_CAP_STYLE_ROUND, D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
    D2D1_DRAW_TEXT_OPTIONS_CLIP, D2D1_ELLIPSE, D2D1_INTERPOLATION_MODE_LINEAR,
    D2D1_LINE_JOIN_ROUND, D2D1_ROUNDED_RECT, D2D1_STROKE_STYLE_PROPERTIES, ID2D1Bitmap1,
    ID2D1Device, ID2D1DeviceContext, ID2D1Factory1, ID2D1SolidColorBrush, ID2D1StrokeStyle,
};
use windows::Win32::Graphics::Direct3D11::ID3D11Device;
use windows::Win32::Graphics::DirectComposition::{
    IDCompositionDevice, IDCompositionTarget, IDCompositionVisual,
};
use windows::Win32::Graphics::DirectWrite::{DWRITE_MEASURING_MODE_NATURAL, IDWriteTextFormat};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_ALPHA_MODE_PREMULTIPLIED, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    DXGI_PRESENT, DXGI_PRESENT_PARAMETERS, DXGI_SCALING_STRETCH, DXGI_SWAP_CHAIN_DESC1,
    DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL, DXGI_USAGE_RENDER_TARGET_OUTPUT, IDXGIFactory2, IDXGISurface,
    IDXGISwapChain1,
};
use windows_numerics::{Matrix3x2, Vector2};

use crate::cache::compute_bitmap_brush_transform;
use crate::dcomp_backend::{CachedBitmap, TextFormats, create_bitmap_brush};
use crate::draw_layout::{RectF32, RoundedRectF32};
use crate::fly_in_math::{
    DirtyRectPx, compute_comet_trail_segments, compute_fly_in_card_layout,
    compute_frame_dirty_rect_px, compute_shockwave_draw, compute_sparkle_draws, union_dirty_rects,
};
use crate::{RenderError, ThemePalette, ThumbnailPreview};

fn to_d2d_rect(r: RectF32) -> D2D_RECT_F {
    D2D_RECT_F {
        left: r.left,
        top: r.top,
        right: r.right,
        bottom: r.bottom,
    }
}

fn to_d2d_rounded_rect(rr: RoundedRectF32) -> D2D1_ROUNDED_RECT {
    D2D1_ROUNDED_RECT {
        rect: to_d2d_rect(rr.rect),
        radiusX: rr.radius_x,
        radiusY: rr.radius_y,
    }
}

fn to_color_f(c: Rgba, alpha_mul: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: c.r as f32 / 255.0,
        g: c.g as f32 / 255.0,
        b: c.b as f32 / 255.0,
        a: (c.a as f32 / 255.0) * alpha_mul.clamp(0.0, 1.0),
    }
}

/// Lightweight per-flight DirectComposition surface bound to a click-through cropped HWND.
pub struct FlyInOverlaySurface {
    swap_chain: IDXGISwapChain1,
    dcomp_device: IDCompositionDevice,
    _dcomp_target: IDCompositionTarget,
    _dcomp_visual: IDCompositionVisual,
    d2d_ctx: ID2D1DeviceContext,
    brush: ID2D1SolidColorBrush,
    round_stroke: Option<ID2D1StrokeStyle>,
    _target_bitmap: ID2D1Bitmap1,
    thumb: Option<CachedBitmap>,
    origin_dip: (f32, f32),
    width_px: u32,
    height_px: u32,
    dpi: f32,
    presented_frames: u32,
    prev_dirty_px: Option<DirtyRectPx>,
}

impl FlyInOverlaySurface {
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn new(
        hwnd: HWND,
        width_px: u32,
        height_px: u32,
        dpi: f32,
        origin_dip: (f32, f32),
        d3d_device: &ID3D11Device,
        dxgi_factory: &IDXGIFactory2,
        dcomp_device: &IDCompositionDevice,
        d2d_factory: &ID2D1Factory1,
        d2d_device: &ID2D1Device,
        thumb: Option<&ThumbnailPreview>,
    ) -> Result<Self, RenderError> {
        let w = width_px.max(1);
        let h = height_px.max(1);
        let dpi = if dpi.is_finite() { dpi.max(48.0) } else { 96.0 };

        let sc_desc = DXGI_SWAP_CHAIN_DESC1 {
            Width: w,
            Height: h,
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
            unsafe { dxgi_factory.CreateSwapChainForComposition(d3d_device, &sc_desc, None) }
                .map_err(|e| RenderError::Api(format!("FlyIn swapchain: {e}")))?;

        let dcomp_target = unsafe { dcomp_device.CreateTargetForHwnd(hwnd, true) }
            .map_err(|e| RenderError::Api(format!("FlyIn CreateTargetForHwnd: {e}")))?;
        let dcomp_visual = unsafe { dcomp_device.CreateVisual() }
            .map_err(|e| RenderError::Api(format!("FlyIn CreateVisual: {e}")))?;
        unsafe { dcomp_visual.SetContent(&swap_chain) }
            .map_err(|e| RenderError::Api(format!("FlyIn SetContent: {e}")))?;
        unsafe { dcomp_target.SetRoot(&dcomp_visual) }
            .map_err(|e| RenderError::Api(format!("FlyIn SetRoot: {e}")))?;

        let d2d_ctx = unsafe { d2d_device.CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE) }
            .map_err(|e| RenderError::Api(format!("FlyIn CreateDeviceContext: {e}")))?;
        unsafe { d2d_ctx.SetDpi(dpi, dpi) };

        let surface: IDXGISurface = unsafe { swap_chain.GetBuffer(0) }
            .map_err(|e| RenderError::Api(format!("FlyIn GetBuffer: {e}")))?;
        let target_props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: dpi,
            dpiY: dpi,
            bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            ..Default::default()
        };
        let target_bitmap =
            unsafe { d2d_ctx.CreateBitmapFromDxgiSurface(&surface, Some(&target_props)) }
                .map_err(|e| RenderError::Api(format!("FlyIn target bitmap: {e}")))?;
        unsafe { d2d_ctx.SetTarget(&target_bitmap) };

        let brush = unsafe {
            d2d_ctx.CreateSolidColorBrush(
                &D2D1_COLOR_F {
                    r: 1.0,
                    g: 1.0,
                    b: 1.0,
                    a: 1.0,
                },
                None,
            )
        }
        .map_err(|e| RenderError::Api(format!("FlyIn brush: {e}")))?;

        let stroke_props = D2D1_STROKE_STYLE_PROPERTIES {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            ..Default::default()
        };
        let round_stroke = unsafe {
            windows::Win32::Graphics::Direct2D::ID2D1Factory::CreateStrokeStyle(
                d2d_factory,
                &stroke_props,
                None,
            )
        }
        .ok();

        let thumb = thumb.and_then(|t| {
            let pitch = t.width.saturating_mul(4);
            let expected = (pitch as usize).saturating_mul(t.height as usize);
            if t.width == 0 || t.height == 0 || expected == 0 || t.bgra.len() < expected {
                return None;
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
            let bitmap = unsafe {
                d2d_ctx.CreateBitmap(
                    D2D_SIZE_U {
                        width: t.width,
                        height: t.height,
                    },
                    Some(t.bgra.as_ptr().cast()),
                    pitch,
                    &props,
                )
            }
            .ok()?;
            let brush = create_bitmap_brush(&d2d_ctx, &bitmap);
            Some(CachedBitmap { bitmap, brush })
        });

        Ok(Self {
            swap_chain,
            dcomp_device: dcomp_device.clone(),
            _dcomp_target: dcomp_target,
            _dcomp_visual: dcomp_visual,
            d2d_ctx,
            brush,
            round_stroke,
            _target_bitmap: target_bitmap,
            thumb,
            origin_dip,
            width_px: w,
            height_px: h,
            dpi,
            presented_frames: 0,
            prev_dirty_px: None,
        })
    }

    /// Commits pending DirectComposition updates on the shared composition device.
    pub fn commit(&self) -> Result<(), RenderError> {
        unsafe { self.dcomp_device.Commit() }
            .map_err(|e| RenderError::Api(format!("FlyIn dcomp Commit: {e}")))
    }

    /// Renders one frame of the sweeping S-curve fly-in animation and presents to the cropped
    /// swapchain. Pass `commit = false` during the main animation tick so the primary island's
    /// `render_frame()` commits both surfaces atomically in a single `IDCompositionDevice::Commit()`.
    pub fn render(
        &mut self,
        frame: &FlyInFrame,
        kind: &FlyInKind,
        palette: &ThemePalette,
        formats: &TextFormats,
        commit: bool,
    ) -> Result<(), RenderError> {
        let accent = kind.accent();
        let white = Rgba::rgb(255, 255, 255);
        let clear = D2D1_COLOR_F {
            r: 0.0,
            g: 0.0,
            b: 0.0,
            a: 0.0,
        };
        let base_xf = Matrix3x2::translation(-self.origin_dip.0, -self.origin_dip.1);

        unsafe {
            self.d2d_ctx.BeginDraw();
            self.d2d_ctx.SetTransform(&Matrix3x2::identity());
            self.d2d_ctx.Clear(Some(&clear));
            self.d2d_ctx.SetTransform(&base_xf);
        }

        // 1. Multi-layer tapered luminous comet ribbon along the S-curve trail.
        let trail_segments = compute_comet_trail_segments(&frame.trail);
        if !trail_segments.is_empty() {
            let stroke_ref = self.round_stroke.as_ref();
            for seg in trail_segments {
                let p0 = Vector2 {
                    X: seg.p0.0,
                    Y: seg.p0.1,
                };
                let p1 = Vector2 {
                    X: seg.p1.0,
                    Y: seg.p1.1,
                };
                unsafe {
                    // Outer dreamy glow aura
                    self.brush.SetColor(&to_color_f(accent, seg.outer_alpha));
                    self.d2d_ctx
                        .DrawLine(p0, p1, &self.brush, seg.outer_width, stroke_ref);
                    // Vivid mid accent ribbon
                    self.brush.SetColor(&to_color_f(accent, seg.mid_alpha));
                    self.d2d_ctx
                        .DrawLine(p0, p1, &self.brush, seg.mid_width, stroke_ref);
                    // White-hot inner core filament
                    self.brush.SetColor(&to_color_f(white, seg.core_alpha));
                    self.d2d_ctx
                        .DrawLine(p0, p1, &self.brush, seg.core_width, stroke_ref);
                }
            }
        }

        // 2. Drifting twinkling bokeh sparkles along the comet wake.
        for sp in compute_sparkle_draws(&frame.sparkles) {
            let pt = Vector2 { X: sp.x, Y: sp.y };
            unsafe {
                self.brush.SetColor(&to_color_f(accent, sp.glow_alpha));
                self.d2d_ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: pt,
                        radiusX: sp.glow_radius,
                        radiusY: sp.glow_radius,
                    },
                    &self.brush,
                );
                self.brush.SetColor(&to_color_f(white, sp.core_alpha));
                self.d2d_ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: pt,
                        radiusX: sp.core_radius,
                        radiusY: sp.core_radius,
                    },
                    &self.brush,
                );
            }
        }

        // 3. Expanding impact energy shockwave right at the island bottom-center entry.
        if let Some(sw) =
            compute_shockwave_draw(frame.shockwave_progress, frame.target.x, frame.target.y)
        {
            let center = Vector2 { X: sw.cx, Y: sw.cy };
            unsafe {
                self.brush.SetColor(&to_color_f(accent, sw.fill_alpha));
                self.d2d_ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: center,
                        radiusX: sw.fill_rx,
                        radiusY: sw.fill_ry,
                    },
                    &self.brush,
                );
                self.brush.SetColor(&to_color_f(accent, sw.outer_alpha));
                self.d2d_ctx.DrawEllipse(
                    &D2D1_ELLIPSE {
                        point: center,
                        radiusX: sw.outer_rx,
                        radiusY: sw.outer_ry,
                    },
                    &self.brush,
                    sw.outer_stroke,
                    None,
                );
                self.brush.SetColor(&to_color_f(white, sw.inner_alpha));
                self.d2d_ctx.DrawEllipse(
                    &D2D1_ELLIPSE {
                        point: center,
                        radiusX: sw.inner_rx,
                        radiusY: sw.inner_ry,
                    },
                    &self.brush,
                    sw.inner_stroke,
                    None,
                );
            }
        }

        // 4. Flying card (thumbnail or frosted clipboard pill) with velocity banking & rim glow.
        if let Some(card) = compute_fly_in_card_layout(frame) {
            let card_alpha = card.card_alpha;
            let mut prev_xf = Matrix3x2::identity();
            unsafe { self.d2d_ctx.GetTransform(&mut prev_xf) };
            let rot = Matrix3x2::rotation_around(
                frame.rotation_deg as f32,
                Vector2 {
                    X: card.cx,
                    Y: card.cy,
                },
            ) * prev_xf;
            unsafe { self.d2d_ctx.SetTransform(&rot) };

            let card_rr = to_d2d_rounded_rect(card.card_rr);
            let shadow_rr = to_d2d_rounded_rect(card.shadow_rr);
            let glow_rr = to_d2d_rounded_rect(card.glow_rr);
            unsafe {
                self.brush
                    .SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 115), card_alpha));
                self.d2d_ctx.FillRoundedRectangle(&shadow_rr, &self.brush);
                self.brush.SetColor(&to_color_f(accent, card.glow_alpha));
                self.d2d_ctx.FillRoundedRectangle(&glow_rr, &self.brush);
            }

            match kind {
                FlyInKind::Screenshot { .. } => {
                    unsafe {
                        self.brush
                            .SetColor(&to_color_f(palette.surface, card_alpha * 0.96));
                        self.d2d_ctx.FillRoundedRectangle(&card_rr, &self.brush);
                    }
                    if let Some(thumb) = &self.thumb {
                        let inner = card.screenshot_inner_rect;
                        let inner_rect = D2D_RECT_F {
                            left: inner.left as f32,
                            top: inner.top as f32,
                            right: inner.right as f32,
                            bottom: inner.bottom as f32,
                        };
                        let inner_radius = card.screenshot_inner_radius;
                        let thumb_alpha = card_alpha.clamp(0.0, 1.0);
                        if let Some(bmp_brush) = thumb.brush.as_ref() {
                            let px_size = unsafe { thumb.bitmap.GetPixelSize() };
                            let xf = compute_bitmap_brush_transform(
                                inner,
                                px_size.width,
                                px_size.height,
                            );
                            let brush_xf = Matrix3x2::scale(xf.scale_x, xf.scale_y)
                                * Matrix3x2::translation(xf.tx, xf.ty);
                            let inner_rr = D2D1_ROUNDED_RECT {
                                rect: inner_rect,
                                radiusX: inner_radius,
                                radiusY: inner_radius,
                            };
                            unsafe {
                                bmp_brush.SetTransform(&brush_xf);
                                bmp_brush.SetOpacity(thumb_alpha);
                                self.d2d_ctx.FillRoundedRectangle(&inner_rr, bmp_brush);
                            }
                        } else {
                            unsafe {
                                self.d2d_ctx.DrawBitmap(
                                    &thumb.bitmap,
                                    Some(&inner_rect),
                                    thumb_alpha,
                                    D2D1_INTERPOLATION_MODE_LINEAR,
                                    None,
                                    None,
                                );
                            }
                        }
                    }
                }
                FlyInKind::ClipboardText { preview, .. } => {
                    unsafe {
                        self.brush
                            .SetColor(&to_color_f(palette.surface, card_alpha * 0.96));
                        self.d2d_ctx.FillRoundedRectangle(&card_rr, &self.brush);
                    }
                    if let Some(clip) = card.clipboard_content {
                        let badge_rect = to_d2d_rect(clip.badge_rect);
                        let badge_rr = D2D1_ROUNDED_RECT {
                            rect: badge_rect,
                            radiusX: clip.badge_radius,
                            radiusY: clip.badge_radius,
                        };
                        unsafe {
                            self.brush.SetColor(&to_color_f(accent, card_alpha * 0.25));
                            self.d2d_ctx.FillRoundedRectangle(&badge_rr, &self.brush);
                        }
                        draw_overlay_text(
                            &self.d2d_ctx,
                            &self.brush,
                            &formats.glyph,
                            "\u{E8C8}",
                            badge_rect,
                            accent,
                            card_alpha,
                        );
                        if let Some(text_rect) = clip.text_rect {
                            draw_overlay_text(
                                &self.d2d_ctx,
                                &self.brush,
                                &formats.subtitle,
                                preview,
                                to_d2d_rect(text_rect),
                                palette.text_primary,
                                card_alpha,
                            );
                        }
                    }
                }
            }

            // Crisp luminous accent + specular white rim border on the flying card.
            unsafe {
                self.brush.SetColor(&to_color_f(accent, card_alpha * 0.92));
                self.d2d_ctx
                    .DrawRoundedRectangle(&card_rr, &self.brush, 1.6, None);
                self.brush.SetColor(&to_color_f(white, card_alpha * 0.50));
                self.d2d_ctx
                    .DrawRoundedRectangle(&card_rr, &self.brush, 0.7, None);
                self.d2d_ctx.SetTransform(&prev_xf);
            }
        }

        let end_res = unsafe { self.d2d_ctx.EndDraw(None, None) }
            .map_err(|e| RenderError::Api(format!("FlyIn EndDraw: {e}")));
        end_res?;

        let curr_dirty = compute_frame_dirty_rect_px(
            frame,
            self.origin_dip,
            self.dpi,
            self.width_px,
            self.height_px,
        );
        let present_dirty = union_dirty_rects(self.prev_dirty_px, curr_dirty);
        self.prev_dirty_px = curr_dirty;

        // Present(0) so the primary island swapchain's Present(1) remains the single VSync clock.
        // After the first two full-surface frames required by DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
        // submit only the union of previous + current dirty rectangles via Present1.
        let hr = if self.presented_frames >= 2
            && let Some(rect) = present_dirty
            && !rect.is_full_surface(self.width_px, self.height_px)
        {
            let mut dirty = RECT {
                left: rect.left,
                top: rect.top,
                right: rect.right,
                bottom: rect.bottom,
            };
            let params = DXGI_PRESENT_PARAMETERS {
                DirtyRectsCount: 1,
                pDirtyRects: &mut dirty,
                pScrollRect: std::ptr::null_mut(),
                pScrollOffset: std::ptr::null_mut(),
            };
            unsafe { self.swap_chain.Present1(0, DXGI_PRESENT(0), &params) }
        } else {
            unsafe { self.swap_chain.Present(0, DXGI_PRESENT(0)) }
        };
        if hr.is_err() {
            return Err(RenderError::Api(format!("FlyIn Present: {hr:?}")));
        }
        self.presented_frames = self.presented_frames.saturating_add(1);

        if commit {
            self.commit()?;
        }
        Ok(())
    }
}

fn draw_overlay_text(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    format: &IDWriteTextFormat,
    text: &str,
    rect: D2D_RECT_F,
    color: Rgba,
    alpha: f32,
) {
    let utf16: Vec<u16> = text.encode_utf16().collect();
    unsafe {
        brush.SetColor(&to_color_f(color, alpha));
        ctx.DrawText(
            &utf16,
            format,
            &rect,
            brush,
            D2D1_DRAW_TEXT_OPTIONS_CLIP,
            DWRITE_MEASURING_MODE_NATURAL,
        );
    }
}
