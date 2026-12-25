//! GPU-accelerated DirectComposition + Direct2D 1.1 monitor overlay rendering the
//! sweeping S-curve fly-in animation for screenshots and copied clipboard text.
//!
//! Shares the primary `DCompRenderer`'s D3D11 / DXGI / DComp / D2D1 / DirectWrite devices
//! so creating the transient overlay takes <2ms and releases 100% of swapchain VRAM once
//! the ~0.58s flight finishes.

use std::mem::ManuallyDrop;

use dland_core::annotation::Rgba;
use dland_core::fly_in::{FlyInFrame, FlyInKind};
use windows::Win32::Foundation::HWND;
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_RECT_F, D2D_SIZE_U, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_PIXEL_FORMAT,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1_ANTIALIAS_MODE_PER_PRIMITIVE, D2D1_BITMAP_OPTIONS_CANNOT_DRAW, D2D1_BITMAP_OPTIONS_NONE,
    D2D1_BITMAP_OPTIONS_TARGET, D2D1_BITMAP_PROPERTIES1, D2D1_CAP_STYLE_ROUND,
    D2D1_DEVICE_CONTEXT_OPTIONS_NONE, D2D1_DRAW_TEXT_OPTIONS_CLIP, D2D1_ELLIPSE,
    D2D1_INTERPOLATION_MODE_LINEAR, D2D1_LAYER_OPTIONS1_NONE, D2D1_LAYER_PARAMETERS1,
    D2D1_LINE_JOIN_ROUND, D2D1_ROUNDED_RECT, D2D1_STROKE_STYLE_PROPERTIES, ID2D1Bitmap1,
    ID2D1Device, ID2D1DeviceContext, ID2D1Factory1, ID2D1Geometry, ID2D1SolidColorBrush,
    ID2D1StrokeStyle,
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
    DXGI_PRESENT, DXGI_SCALING_STRETCH, DXGI_SWAP_CHAIN_DESC1, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
    DXGI_USAGE_RENDER_TARGET_OUTPUT, IDXGIFactory2, IDXGISurface, IDXGISwapChain1,
};
use windows_numerics::{Matrix3x2, Vector2};

use crate::dcomp_backend::TextFormats;
use crate::{RenderError, ThemePalette, ThumbnailPreview, d2d_draw};

fn to_color_f(c: Rgba, alpha_mul: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: c.r as f32 / 255.0,
        g: c.g as f32 / 255.0,
        b: c.b as f32 / 255.0,
        a: (c.a as f32 / 255.0) * alpha_mul.clamp(0.0, 1.0),
    }
}

/// Lightweight per-flight DirectComposition surface bound to a click-through monitor HWND.
pub struct FlyInOverlaySurface {
    swap_chain: IDXGISwapChain1,
    dcomp_device: IDCompositionDevice,
    _dcomp_target: IDCompositionTarget,
    _dcomp_visual: IDCompositionVisual,
    d2d_factory: ID2D1Factory1,
    d2d_ctx: ID2D1DeviceContext,
    brush: ID2D1SolidColorBrush,
    round_stroke: Option<ID2D1StrokeStyle>,
    _target_bitmap: ID2D1Bitmap1,
    thumb_bitmap: Option<ID2D1Bitmap1>,
}

impl FlyInOverlaySurface {
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn new(
        hwnd: HWND,
        width_px: u32,
        height_px: u32,
        dpi: f32,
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

        let thumb_bitmap = thumb.and_then(|t| {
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
            unsafe {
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
            .ok()
        });

        Ok(Self {
            swap_chain,
            dcomp_device: dcomp_device.clone(),
            _dcomp_target: dcomp_target,
            _dcomp_visual: dcomp_visual,
            d2d_factory: d2d_factory.clone(),
            d2d_ctx,
            brush,
            round_stroke,
            _target_bitmap: target_bitmap,
            thumb_bitmap,
        })
    }

    /// Renders one frame of the sweeping S-curve fly-in animation and commits via DirectComposition.
    pub fn render(
        &self,
        frame: &FlyInFrame,
        kind: &FlyInKind,
        palette: &ThemePalette,
        formats: &TextFormats,
    ) -> Result<(), RenderError> {
        let accent = kind.accent();
        let white = Rgba::rgb(255, 255, 255);
        let clear = D2D1_COLOR_F {
            r: 0.0,
            g: 0.0,
            b: 0.0,
            a: 0.0,
        };

        unsafe { self.d2d_ctx.BeginDraw() };
        unsafe { self.d2d_ctx.Clear(Some(&clear)) };

        // 1. Multi-layer tapered luminous comet ribbon along the S-curve trail.
        if frame.trail.len() >= 2 {
            let stroke_ref = self.round_stroke.as_ref();
            for pair in frame.trail.windows(2) {
                let a = pair[0];
                let b = pair[1];
                let hf = (0.5 * (a.head_factor + b.head_factor)) as f32;
                let curve_fade = hf * hf;
                let p0 = Vector2 {
                    X: a.pos.x as f32,
                    Y: a.pos.y as f32,
                };
                let p1 = Vector2 {
                    X: b.pos.x as f32,
                    Y: b.pos.y as f32,
                };
                // Outer dreamy glow aura
                unsafe {
                    self.brush.SetColor(&to_color_f(accent, 0.20 * curve_fade));
                    self.d2d_ctx
                        .DrawLine(p0, p1, &self.brush, 2.0 + 18.0 * curve_fade, stroke_ref);
                    // Vivid mid accent ribbon
                    self.brush.SetColor(&to_color_f(accent, 0.62 * curve_fade));
                    self.d2d_ctx
                        .DrawLine(p0, p1, &self.brush, 1.0 + 6.8 * curve_fade, stroke_ref);
                    // White-hot inner core filament
                    self.brush.SetColor(&to_color_f(white, 0.88 * curve_fade));
                    self.d2d_ctx
                        .DrawLine(p0, p1, &self.brush, 0.5 + 2.4 * curve_fade, stroke_ref);
                }
            }
        }

        // 2. Drifting twinkling bokeh sparkles along the comet wake.
        for sp in &frame.sparkles {
            let sa = sp.alpha as f32;
            if sa <= 0.02 {
                continue;
            }
            let r = sp.radius_dip as f32;
            let pt = Vector2 {
                X: sp.pos.x as f32,
                Y: sp.pos.y as f32,
            };
            unsafe {
                self.brush.SetColor(&to_color_f(accent, sa * 0.35));
                self.d2d_ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: pt,
                        radiusX: r * 2.4,
                        radiusY: r * 2.4,
                    },
                    &self.brush,
                );
                self.brush.SetColor(&to_color_f(white, sa));
                self.d2d_ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: pt,
                        radiusX: r,
                        radiusY: r,
                    },
                    &self.brush,
                );
            }
        }

        // 3. Expanding impact energy shockwave right at the island bottom-center entry.
        if frame.shockwave_progress > 0.01 && frame.shockwave_progress < 0.99 {
            let p = frame.shockwave_progress as f32;
            let ease = 1.0 - (1.0 - p).powi(3);
            let ring_alpha = (1.0 - p).powi(2);
            let rx = 14.0 + 54.0 * ease;
            let ry = 8.0 + 22.0 * ease;
            let center = Vector2 {
                X: frame.target.x as f32,
                Y: frame.target.y as f32,
            };
            unsafe {
                self.brush.SetColor(&to_color_f(accent, 0.30 * ring_alpha));
                self.d2d_ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: center,
                        radiusX: rx * 0.72,
                        radiusY: ry * 0.72,
                    },
                    &self.brush,
                );
                self.brush.SetColor(&to_color_f(accent, 0.78 * ring_alpha));
                self.d2d_ctx.DrawEllipse(
                    &D2D1_ELLIPSE {
                        point: center,
                        radiusX: rx,
                        radiusY: ry,
                    },
                    &self.brush,
                    2.8 * (1.0 - p * 0.65),
                    None,
                );
                self.brush.SetColor(&to_color_f(white, 0.72 * ring_alpha));
                self.d2d_ctx.DrawEllipse(
                    &D2D1_ELLIPSE {
                        point: center,
                        radiusX: rx * 0.84,
                        radiusY: ry * 0.84,
                    },
                    &self.brush,
                    1.2,
                    None,
                );
            }
        }

        // 4. Flying card (thumbnail or frosted clipboard pill) with velocity banking & rim glow.
        let card_alpha = frame.card_alpha as f32;
        if card_alpha > 0.02 {
            let cx = frame.center.x as f32;
            let cy = frame.center.y as f32;
            let hw = (frame.card_width * 0.5) as f32;
            let hh = (frame.card_height * 0.5) as f32;
            let radius = (frame.corner_radius as f32).min(hw).min(hh);

            let mut prev_xf = Matrix3x2::identity();
            unsafe { self.d2d_ctx.GetTransform(&mut prev_xf) };
            let rot =
                Matrix3x2::rotation_around(frame.rotation_deg as f32, Vector2 { X: cx, Y: cy })
                    * prev_xf;
            unsafe { self.d2d_ctx.SetTransform(&rot) };

            let card_rect = D2D_RECT_F {
                left: cx - hw,
                top: cy - hh,
                right: cx + hw,
                bottom: cy + hh,
            };
            let card_rr = D2D1_ROUNDED_RECT {
                rect: card_rect,
                radiusX: radius,
                radiusY: radius,
            };

            // Soft multi-layer elevation shadow + outer accent glow aura.
            let shadow_rr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: card_rect.left - 3.0,
                    top: card_rect.top + 4.0,
                    right: card_rect.right + 3.0,
                    bottom: card_rect.bottom + 8.0,
                },
                radiusX: radius + 3.0,
                radiusY: radius + 3.0,
            };
            let glow_pad = 5.5 + (frame.lift_glow as f32) * 4.5;
            let glow_rr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: card_rect.left - glow_pad,
                    top: card_rect.top - glow_pad,
                    right: card_rect.right + glow_pad,
                    bottom: card_rect.bottom + glow_pad,
                },
                radiusX: radius + glow_pad,
                radiusY: radius + glow_pad,
            };
            unsafe {
                self.brush
                    .SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 115), card_alpha));
                self.d2d_ctx.FillRoundedRectangle(&shadow_rr, &self.brush);
                self.brush.SetColor(&to_color_f(
                    accent,
                    card_alpha * (0.24 + 0.24 * frame.lift_glow as f32),
                ));
                self.d2d_ctx.FillRoundedRectangle(&glow_rr, &self.brush);
            }

            match kind {
                FlyInKind::Screenshot { .. } => {
                    unsafe {
                        self.brush
                            .SetColor(&to_color_f(palette.surface, card_alpha * 0.96));
                        self.d2d_ctx.FillRoundedRectangle(&card_rr, &self.brush);
                    }
                    if let Some(bmp) = &self.thumb_bitmap {
                        let inner = dland_core::squircle::RectF64::from_xywh(
                            (card_rect.left + 2.0) as f64,
                            (card_rect.top + 2.0) as f64,
                            (frame.card_width - 4.0).max(4.0),
                            (frame.card_height - 4.0).max(4.0),
                        );
                        if let Ok(clip) = d2d_draw::create_squircle_geometry(
                            &self.d2d_factory,
                            inner,
                            (radius as f64 - 1.5).max(2.0),
                        ) {
                            let mask: ID2D1Geometry = clip.into();
                            let mut layer = D2D1_LAYER_PARAMETERS1 {
                                contentBounds: D2D_RECT_F {
                                    left: inner.left as f32,
                                    top: inner.top as f32,
                                    right: inner.right as f32,
                                    bottom: inner.bottom as f32,
                                },
                                geometricMask: ManuallyDrop::new(Some(mask)),
                                maskAntialiasMode: D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
                                maskTransform: Matrix3x2::identity(),
                                opacity: card_alpha,
                                opacityBrush: ManuallyDrop::new(None),
                                layerOptions: D2D1_LAYER_OPTIONS1_NONE,
                            };
                            unsafe {
                                self.d2d_ctx.PushLayer(&layer, None);
                                ManuallyDrop::drop(&mut layer.geometricMask);
                                ManuallyDrop::drop(&mut layer.opacityBrush);
                                self.d2d_ctx.DrawBitmap(
                                    bmp,
                                    Some(&D2D_RECT_F {
                                        left: inner.left as f32,
                                        top: inner.top as f32,
                                        right: inner.right as f32,
                                        bottom: inner.bottom as f32,
                                    }),
                                    1.0,
                                    D2D1_INTERPOLATION_MODE_LINEAR,
                                    None,
                                    None,
                                );
                                self.d2d_ctx.PopLayer();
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
                    if frame.card_width > 56.0 && frame.card_height > 20.0 {
                        let badge_size = (frame.card_height - 12.0).clamp(12.0, 24.0) as f32;
                        let badge_rect = D2D_RECT_F {
                            left: card_rect.left + 8.0,
                            top: cy - badge_size * 0.5,
                            right: card_rect.left + 8.0 + badge_size,
                            bottom: cy + badge_size * 0.5,
                        };
                        let badge_rr = D2D1_ROUNDED_RECT {
                            rect: badge_rect,
                            radiusX: badge_size * 0.35,
                            radiusY: badge_size * 0.35,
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
                        let text_rect = D2D_RECT_F {
                            left: badge_rect.right + 7.0,
                            top: card_rect.top + 3.0,
                            right: card_rect.right - 10.0,
                            bottom: card_rect.bottom - 3.0,
                        };
                        if text_rect.right > text_rect.left + 12.0 {
                            draw_overlay_text(
                                &self.d2d_ctx,
                                &self.brush,
                                &formats.subtitle,
                                preview,
                                text_rect,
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

        // Present(0) so the primary island swapchain's Present(1) remains the single VSync clock.
        let hr = unsafe { self.swap_chain.Present(0, DXGI_PRESENT(0)) };
        if hr.is_err() {
            return Err(RenderError::Api(format!("FlyIn Present: {hr:?}")));
        }
        unsafe { self.dcomp_device.Commit() }
            .map_err(|e| RenderError::Api(format!("FlyIn dcomp Commit: {e}")))?;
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
