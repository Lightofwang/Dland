//! Shared Direct2D 1.1 + DirectWrite annotation renderer used by BOTH the live
//! screenshot overlay (`ID2D1HwndRenderTarget`) and the offscreen WIC exporter
//! (`CreateWicBitmapRenderTarget`) so preview and exported PNG/Clipboard images
//! match pixel-for-pixel (including CJK DirectWrite text and WeChat tapered arrows).

use dland_core::annotation::{
    Annotation, AnnotationKind, AnnotationStyle, ArrowStyle, PointF32, Rgba, smooth_polyline,
};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_RECT_F, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_FIGURE_BEGIN_FILLED,
    D2D1_FIGURE_BEGIN_HOLLOW, D2D1_FIGURE_END_CLOSED, D2D1_FIGURE_END_OPEN, D2D1_PIXEL_FORMAT,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1_CAP_STYLE_ROUND, D2D1_DASH_STYLE_DASH, D2D1_ELLIPSE, D2D1_FACTORY_TYPE_SINGLE_THREADED,
    D2D1_LINE_JOIN_ROUND, D2D1_RENDER_TARGET_PROPERTIES, D2D1_RENDER_TARGET_TYPE_SOFTWARE,
    D2D1_ROUNDED_RECT, D2D1_STROKE_STYLE_PROPERTIES, D2D1CreateFactory, ID2D1Factory,
    ID2D1RenderTarget, ID2D1SolidColorBrush, ID2D1StrokeStyle,
};
use windows::Win32::Graphics::DirectWrite::{
    DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL,
    DWRITE_FONT_WEIGHT_BOLD, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
    DWRITE_PARAGRAPH_ALIGNMENT_NEAR, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_TEXT_ALIGNMENT_LEADING,
    DWRITE_TEXT_METRICS, DWRITE_WORD_WRAPPING_NO_WRAP, DWriteCreateFactory, IDWriteFactory,
    IDWriteTextFormat,
};
use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM;
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_WICPixelFormat32bppPBGRA, IWICImagingFactory,
    WICBitmapCacheOnLoad,
};
use windows::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
};
use windows::core::w;
use windows_numerics::Vector2;

use crate::CaptureError;
use crate::compositor::{apply_mosaic_annotations, flatten_annotations_software};

pub fn to_color_f(c: Rgba, alpha_mul: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: c.r as f32 / 255.0,
        g: c.g as f32 / 255.0,
        b: c.b as f32 / 255.0,
        a: (c.a as f32 / 255.0) * alpha_mul.clamp(0.0, 1.0),
    }
}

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

/// Draws a single vector/text annotation on `rt` shifting coordinates by `-origin`.
/// Mosaic annotations are pre-baked into the base bitmap before calling this function.
pub fn draw_annotation(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    dwrite: &IDWriteFactory,
    brush: &ID2D1SolidColorBrush,
    origin: (f32, f32),
    item: &Annotation,
    selected: bool,
) {
    let ox = origin.0;
    let oy = origin.1;
    let style = &item.style;
    let stroke = style.stroke_width.clamp(1.0, 32.0);
    let stroke_style = create_round_stroke(factory, style.dashed);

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
                PointF32::new(start.x - ox, start.y - oy),
                PointF32::new(end.x - ox, end.y - oy),
                stroke,
                *arrow_style,
                style.color,
            );
        }
        AnnotationKind::Freehand(pts) => {
            let smoothed = smooth_polyline(pts, 1.2);
            draw_d2d_polyline(
                rt,
                factory,
                brush,
                &smoothed,
                origin,
                stroke,
                style.color,
                1.0,
            );
        }
        AnnotationKind::Highlighter(pts) => {
            draw_d2d_polyline(
                rt,
                factory,
                brush,
                pts,
                origin,
                (stroke * 4.5).max(16.0),
                style.color,
                0.38,
            );
        }
        AnnotationKind::Text { pos, content } => {
            draw_text_annotation(
                rt,
                dwrite,
                brush,
                PointF32::new(pos.x - ox, pos.y - oy),
                content,
                style,
            );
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
                let tx = t.x - ox;
                let ty = t.y - oy;
                draw_step_tail(rt, factory, brush, cx, cy, tx, ty, style.color);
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
            if let Ok(fmt) = unsafe {
                dwrite.CreateTextFormat(
                    w!("Segoe UI"),
                    None,
                    DWRITE_FONT_WEIGHT_BOLD,
                    DWRITE_FONT_STYLE_NORMAL,
                    DWRITE_FONT_STRETCH_NORMAL,
                    13.0,
                    w!("en-US"),
                )
            } {
                let _ = unsafe { fmt.SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER) };
                let _ = unsafe { fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER) };
                let _ = unsafe { fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP) };
                let text = number.to_string();
                let wide: Vec<u16> = text.encode_utf16().collect();
                let rect = D2D_RECT_F {
                    left: cx - r,
                    top: cy - r,
                    right: cx + r,
                    bottom: cy + r,
                };
                let text_col = if (style.color.r as u32 * 299
                    + style.color.g as u32 * 587
                    + style.color.b as u32 * 114)
                    / 1000
                    > 175
                {
                    Rgba::rgb(24, 24, 24)
                } else {
                    Rgba::rgb(255, 255, 255)
                };
                unsafe {
                    brush.SetColor(&to_color_f(text_col, 1.0));
                    rt.DrawText(
                        &wide,
                        &fmt,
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
        let bb = item.bounding_box().inflate(4);
        let sel_rect = D2D_RECT_F {
            left: bb.x as f32 - ox,
            top: bb.y as f32 - oy,
            right: bb.right() as f32 - ox,
            bottom: bb.bottom() as f32 - oy,
        };
        let dash = create_round_stroke(factory, true);
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgb(0x10, 0xAE, 0xFF), 0.95));
            rt.DrawRectangle(&sel_rect, brush, 1.25, dash.as_ref());
        }
    }
}

/// Measures text width/height in pixels for live text caret & IME candidate anchoring.
pub fn measure_text_block(
    dwrite: &IDWriteFactory,
    content: &str,
    style: &AnnotationStyle,
) -> (f32, f32) {
    let font_size = style.font_size.clamp(12.0, 64.0);
    let sample = if content.is_empty() { " " } else { content };
    let Ok(fmt) = create_annotation_text_format(dwrite, style) else {
        let lines = sample.split('\n').count().max(1) as f32;
        return (
            sample.chars().count().max(1) as f32 * font_size * 0.65,
            lines * font_size * 1.35,
        );
    };
    let wide: Vec<u16> = sample.encode_utf16().collect();
    let Ok(layout) = (unsafe { dwrite.CreateTextLayout(&wide, &fmt, 2048.0, 2048.0) }) else {
        return (font_size, font_size * 1.35);
    };
    let mut metrics = DWRITE_TEXT_METRICS::default();
    if unsafe { layout.GetMetrics(&mut metrics) }.is_ok() {
        (
            metrics.widthIncludingTrailingWhitespace.max(4.0),
            metrics.height.max(font_size * 1.3),
        )
    } else {
        (font_size, font_size * 1.35)
    }
}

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

pub fn draw_text_annotation(
    rt: &ID2D1RenderTarget,
    dwrite: &IDWriteFactory,
    brush: &ID2D1SolidColorBrush,
    pos: PointF32,
    content: &str,
    style: &AnnotationStyle,
) {
    if content.is_empty() {
        return;
    }
    let Ok(fmt) = create_annotation_text_format(dwrite, style) else {
        return;
    };
    let (tw, th) = measure_text_block(dwrite, content, style);
    if style.text_bg_pill {
        let pad_x = 8.0;
        let pad_y = 4.0;
        let rr = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: pos.x - pad_x,
                top: pos.y - pad_y,
                right: pos.x + tw + pad_x,
                bottom: pos.y + th + pad_y,
            },
            radiusX: 6.0,
            radiusY: 6.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0x14, 0x14, 0x16, 0xCC), 1.0));
            rt.FillRoundedRectangle(&rr, brush);
        }
    }
    let wide: Vec<u16> = content.encode_utf16().collect();
    let rect = D2D_RECT_F {
        left: pos.x,
        top: pos.y,
        right: pos.x + tw + 16.0,
        bottom: pos.y + th + 16.0,
    };
    unsafe {
        // Subtle 1px drop shadow improves readability on bright & busy backgrounds.
        if !style.text_bg_pill {
            let shadow_rect = D2D_RECT_F {
                left: rect.left + 1.0,
                top: rect.top + 1.0,
                right: rect.right + 1.0,
                bottom: rect.bottom + 1.0,
            };
            brush.SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 140), 1.0));
            rt.DrawText(
                &wide,
                &fmt,
                &shadow_rect,
                brush,
                Default::default(),
                Default::default(),
            );
        }
        brush.SetColor(&to_color_f(style.color, 1.0));
        rt.DrawText(
            &wide,
            &fmt,
            &rect,
            brush,
            Default::default(),
            Default::default(),
        );
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_d2d_polyline(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    pts: &[PointF32],
    origin: (f32, f32),
    stroke: f32,
    color: Rgba,
    alpha: f32,
) {
    if pts.is_empty() {
        return;
    }
    if pts.len() == 1 {
        let ell = D2D1_ELLIPSE {
            point: Vector2 {
                X: pts[0].x - origin.0,
                Y: pts[0].y - origin.1,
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
    let Ok(geom) = (unsafe { factory.CreatePathGeometry() }) else {
        return;
    };
    let Ok(sink) = (unsafe { geom.Open() }) else {
        return;
    };
    unsafe {
        sink.BeginFigure(
            Vector2 {
                X: pts[0].x - origin.0,
                Y: pts[0].y - origin.1,
            },
            D2D1_FIGURE_BEGIN_HOLLOW,
        );
        for p in &pts[1..] {
            sink.AddLine(Vector2 {
                X: p.x - origin.0,
                Y: p.y - origin.1,
            });
        }
        sink.EndFigure(D2D1_FIGURE_END_OPEN);
        if sink.Close().is_ok() {
            let ss = create_round_stroke(factory, false);
            brush.SetColor(&to_color_f(color, alpha));
            rt.DrawGeometry(&geom, brush, stroke, ss.as_ref());
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_arrow(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    start: PointF32,
    end: PointF32,
    stroke: f32,
    style: ArrowStyle,
    color: Rgba,
) {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 2.0 {
        return;
    }
    let ux = dx / len;
    let uy = dy / len;
    let px = -uy;
    let py = ux;

    let head_len = (stroke * 4.5 + 10.0).min(len * 0.45);
    let head_half_w = stroke * 2.4 + 4.5;

    match style {
        ArrowStyle::WeChatTapered => {
            // Classic WeChat tapered body widening toward a crisp arrowhead.
            let tail_hw = (stroke * 0.35).max(1.0);
            let neck_hw = (stroke * 1.15).max(2.6);
            let neck = PointF32::new(end.x - ux * head_len * 0.85, end.y - uy * head_len * 0.85);
            let base = PointF32::new(end.x - ux * head_len, end.y - uy * head_len);
            let pts = [
                PointF32::new(start.x + px * tail_hw, start.y + py * tail_hw),
                PointF32::new(neck.x + px * neck_hw, neck.y + py * neck_hw),
                PointF32::new(base.x + px * head_half_w, base.y + py * head_half_w),
                end,
                PointF32::new(base.x - px * head_half_w, base.y - py * head_half_w),
                PointF32::new(neck.x - px * neck_hw, neck.y - py * neck_hw),
                PointF32::new(start.x - px * tail_hw, start.y - py * tail_hw),
            ];
            fill_polygon(rt, factory, brush, &pts, color);
        }
        ArrowStyle::Classic | ArrowStyle::Double => {
            let ss = create_round_stroke(factory, false);
            unsafe {
                brush.SetColor(&to_color_f(color, 1.0));
                rt.DrawLine(
                    Vector2 {
                        X: start.x,
                        Y: start.y,
                    },
                    Vector2 { X: end.x, Y: end.y },
                    brush,
                    stroke,
                    ss.as_ref(),
                );
            }
            let base = PointF32::new(end.x - ux * head_len, end.y - uy * head_len);
            let tri = [
                end,
                PointF32::new(base.x + px * head_half_w, base.y + py * head_half_w),
                PointF32::new(base.x - px * head_half_w, base.y - py * head_half_w),
            ];
            fill_polygon(rt, factory, brush, &tri, color);
            if matches!(style, ArrowStyle::Double) {
                let s_base = PointF32::new(start.x + ux * head_len, start.y + uy * head_len);
                let stri = [
                    start,
                    PointF32::new(s_base.x + px * head_half_w, s_base.y + py * head_half_w),
                    PointF32::new(s_base.x - px * head_half_w, s_base.y - py * head_half_w),
                ];
                fill_polygon(rt, factory, brush, &stri, color);
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_step_tail(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    cx: f32,
    cy: f32,
    tx: f32,
    ty: f32,
    color: Rgba,
) {
    let dx = tx - cx;
    let dy = ty - cy;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 12.0 {
        return;
    }
    let px = -dy / len;
    let py = dx / len;
    let tri = [
        PointF32::new(tx, ty),
        PointF32::new(cx + px * 5.5, cy + py * 5.5),
        PointF32::new(cx - px * 5.5, cy - py * 5.5),
    ];
    fill_polygon(rt, factory, brush, &tri, color);
}

fn fill_polygon(
    rt: &ID2D1RenderTarget,
    factory: &ID2D1Factory,
    brush: &ID2D1SolidColorBrush,
    pts: &[PointF32],
    color: Rgba,
) {
    if pts.len() < 3 {
        return;
    }
    let Ok(geom) = (unsafe { factory.CreatePathGeometry() }) else {
        return;
    };
    let Ok(sink) = (unsafe { geom.Open() }) else {
        return;
    };
    unsafe {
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
        if sink.Close().is_ok() {
            brush.SetColor(&to_color_f(color, 1.0));
            rt.FillGeometry(&geom, brush, None);
        }
    }
}

/// Flattens mosaic + all vector & DirectWrite CJK text annotations onto a cropped BGRA8 buffer
/// via a WIC + Direct2D software render target (falling back to software rasterizer on error).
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
    let mosaiced = apply_mosaic_annotations(base_bgra, width, height, origin, items);
    if mosaiced.is_empty() {
        return mosaiced;
    }
    match flatten_via_wic_rt(&mosaiced, width, height, origin, items) {
        Ok(out) => out,
        Err(_) => flatten_annotations_software(base_bgra, width, height, origin, items),
    }
}

fn flatten_via_wic_rt(
    mosaiced_bgra: &[u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Result<Vec<u8>, CaptureError> {
    let _ = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
    let wic: IWICImagingFactory =
        unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
            .map_err(|e| CaptureError::Export(format!("WIC factory: {e}")))?;

    let stride = width
        .checked_mul(4)
        .ok_or_else(|| CaptureError::Export("stride overflow".into()))?;
    // Base desktop pixels all have alpha=255, so straight BGRA == premultiplied PBGRA.
    let wic_bmp = unsafe {
        wic.CreateBitmapFromMemory(
            width,
            height,
            &GUID_WICPixelFormat32bppPBGRA,
            stride,
            mosaiced_bgra,
        )
    }
    .map_err(|e| CaptureError::Export(format!("WIC CreateBitmapFromMemory: {e}")))?;
    let writable = unsafe { wic.CreateBitmapFromSource(&wic_bmp, WICBitmapCacheOnLoad) }
        .map_err(|e| CaptureError::Export(format!("WIC CreateBitmapFromSource: {e}")))?;

    let d2d_factory: ID2D1Factory =
        unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
            .map_err(|e| CaptureError::Export(format!("D2D1CreateFactory: {e}")))?;
    let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
        .map_err(|e| CaptureError::Export(format!("DWriteCreateFactory: {e}")))?;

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
        draw_annotation(&rt, &d2d_factory, &dwrite, &brush, f_origin, item, false);
    }
    unsafe { rt.EndDraw(None, None) }
        .map_err(|e| CaptureError::Export(format!("WIC RT EndDraw: {e}")))?;

    let mut out = vec![0u8; (stride as usize) * (height as usize)];
    unsafe { writable.CopyPixels(std::ptr::null(), stride, &mut out) }
        .map_err(|e| CaptureError::Export(format!("WIC CopyPixels: {e}")))?;
    for px in out.as_chunks_mut::<4>().0 {
        px[3] = 255;
    }
    Ok(out)
}
