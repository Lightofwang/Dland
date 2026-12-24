//! Direct2D 1.1 + DirectWrite drawing routines for G3 squircle, Dot/Pill/Expanded views,
//! per-digit rolling clock, Split circle, and concentric right-click toolbar.

use std::mem::ManuallyDrop;

use dland_core::annotation::Rgba;
use dland_core::island_state::{TOOLBAR_BUTTON_RADIUS, TOOLBAR_SHELL_RADIUS};
use dland_core::squircle::{PathCmd, RectF64, build_squircle};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_RECT_F, D2D_SIZE_F, D2D1_COLOR_F, D2D1_FIGURE_BEGIN_FILLED, D2D1_FIGURE_END_CLOSED,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1_ANTIALIAS_MODE_PER_PRIMITIVE, D2D1_ARC_SEGMENT, D2D1_ARC_SIZE_LARGE, D2D1_ARC_SIZE_SMALL,
    D2D1_DRAW_TEXT_OPTIONS_CLIP, D2D1_INTERPOLATION_MODE_LINEAR, D2D1_LAYER_OPTIONS1_NONE,
    D2D1_LAYER_PARAMETERS1, D2D1_ROUNDED_RECT, D2D1_SWEEP_DIRECTION_CLOCKWISE,
    D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE, ID2D1Bitmap1, ID2D1DeviceContext, ID2D1Factory1,
    ID2D1Geometry, ID2D1PathGeometry, ID2D1SolidColorBrush,
};
use windows::Win32::Graphics::DirectWrite::{
    DWRITE_MEASURING_MODE_NATURAL, DWRITE_TEXT_METRICS, IDWriteFactory, IDWriteTextFormat,
};
use windows_numerics::{Matrix3x2, Vector2};

use crate::dcomp_backend::TextFormats;
use crate::{IslandFrameState, RenderError, ThemePalette, compute_aspect_fit_rect};

fn to_color_f(c: Rgba, alpha_mul: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: c.r as f32 / 255.0,
        g: c.g as f32 / 255.0,
        b: c.b as f32 / 255.0,
        a: (c.a as f32 / 255.0) * alpha_mul.clamp(0.0, 1.0),
    }
}

fn to_rect_f(r: RectF64) -> D2D_RECT_F {
    D2D_RECT_F {
        left: r.left as f32,
        top: r.top as f32,
        right: r.right as f32,
        bottom: r.bottom as f32,
    }
}

fn to_utf16(s: &str) -> Vec<u16> {
    s.encode_utf16().collect()
}

fn measure_text(dwrite: &IDWriteFactory, text: &str, format: &IDWriteTextFormat) -> f32 {
    if text.is_empty() {
        return 0.0;
    }
    let utf16 = to_utf16(text);
    let Ok(layout) = (unsafe { dwrite.CreateTextLayout(&utf16, format, 4096.0, 64.0) }) else {
        return (text.chars().count() as f32) * 8.5;
    };
    let mut metrics = DWRITE_TEXT_METRICS::default();
    if unsafe { layout.GetMetrics(&mut metrics) }.is_ok() {
        metrics.widthIncludingTrailingWhitespace.ceil()
    } else {
        (text.chars().count() as f32) * 8.5
    }
}

/// Converts `dland_core::squircle::build_squircle` path commands into a Direct2D path geometry.
pub fn create_squircle_geometry(
    factory: &ID2D1Factory1,
    rect: RectF64,
    radius: f64,
) -> Result<ID2D1PathGeometry, RenderError> {
    let geom = unsafe { factory.CreatePathGeometry() }
        .map_err(|e| RenderError::Api(format!("CreatePathGeometry: {e}")))?;
    let sink =
        unsafe { geom.Open() }.map_err(|e| RenderError::Api(format!("PathGeometry::Open: {e}")))?;

    let cmds = build_squircle(rect, radius);
    let mut figure_open = false;

    for cmd in cmds {
        match cmd {
            PathCmd::MoveTo(p) => {
                unsafe {
                    sink.BeginFigure(
                        Vector2 {
                            X: p.x as f32,
                            Y: p.y as f32,
                        },
                        D2D1_FIGURE_BEGIN_FILLED,
                    )
                };
                figure_open = true;
            }
            PathCmd::LineTo(p) => {
                unsafe {
                    sink.AddLine(Vector2 {
                        X: p.x as f32,
                        Y: p.y as f32,
                    })
                };
            }
            PathCmd::ArcTo {
                end,
                radius,
                large_arc,
                clockwise,
            } => {
                unsafe {
                    sink.AddArc(&D2D1_ARC_SEGMENT {
                        point: Vector2 {
                            X: end.x as f32,
                            Y: end.y as f32,
                        },
                        size: D2D_SIZE_F {
                            width: radius as f32,
                            height: radius as f32,
                        },
                        rotationAngle: 0.0,
                        sweepDirection: if clockwise {
                            D2D1_SWEEP_DIRECTION_CLOCKWISE
                        } else {
                            D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE
                        },
                        arcSize: if large_arc {
                            D2D1_ARC_SIZE_LARGE
                        } else {
                            D2D1_ARC_SIZE_SMALL
                        },
                    })
                };
            }
            PathCmd::Close => {
                if figure_open {
                    unsafe { sink.EndFigure(D2D1_FIGURE_END_CLOSED) };
                    figure_open = false;
                }
            }
        }
    }

    if figure_open {
        unsafe { sink.EndFigure(D2D1_FIGURE_END_CLOSED) };
    }
    unsafe { sink.Close() }.map_err(|e| RenderError::Api(format!("GeometrySink::Close: {e}")))?;
    Ok(geom.into())
}

pub fn draw_island(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    dwrite: &IDWriteFactory,
    formats: &TextFormats,
    state: &IslandFrameState,
    thumb: Option<&ID2D1Bitmap1>,
) -> Result<(), RenderError> {
    let transparent = D2D1_COLOR_F {
        r: 0.0,
        g: 0.0,
        b: 0.0,
        a: 0.0,
    };
    unsafe { ctx.Clear(Some(&transparent)) };

    // 1. Main G3 squircle body
    let body_geom = create_squircle_geometry(factory, state.body_rect, state.corner_radius)?;
    unsafe {
        brush.SetColor(&to_color_f(state.palette.surface, 1.0));
        ctx.FillGeometry(&body_geom, brush, None);
        brush.SetColor(&to_color_f(state.palette.border, 1.0));
        ctx.DrawGeometry(&body_geom, brush, 0.75, None);
    }

    // 2. Content clipped strictly inside the G3 body geometry
    let alpha = state.content_opacity.clamp(0.0, 1.0) as f32;
    if !state.dot_mode && alpha > 0.02 {
        let mask_geom: ID2D1Geometry = body_geom.clone().into();
        let mut layer_params = D2D1_LAYER_PARAMETERS1 {
            contentBounds: to_rect_f(state.body_rect),
            geometricMask: ManuallyDrop::new(Some(mask_geom)),
            maskAntialiasMode: D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
            maskTransform: Matrix3x2::identity(),
            opacity: 1.0,
            opacityBrush: ManuallyDrop::new(None),
            layerOptions: D2D1_LAYER_OPTIONS1_NONE,
        };
        unsafe {
            ctx.PushLayer(&layer_params, None);
            // Release our owned COM reference immediately after PushLayer AddRefs it.
            ManuallyDrop::drop(&mut layer_params.geometricMask);
            ManuallyDrop::drop(&mut layer_params.opacityBrush);
        }

        if state.expanded {
            draw_expanded_content(factory, ctx, brush, formats, state, thumb, alpha);
        } else {
            draw_pill_content(factory, ctx, brush, dwrite, formats, state, thumb, alpha);
        }

        unsafe { ctx.PopLayer() };
    }

    // 3. Split transient circle
    if let Some(split_rect) = state.split_rect {
        let split_r = split_rect.width() * 0.5;
        let split_geom = create_squircle_geometry(factory, split_rect, split_r)?;
        unsafe {
            brush.SetColor(&to_color_f(state.palette.surface, 1.0));
            ctx.FillGeometry(&split_geom, brush, None);
            brush.SetColor(&to_color_f(state.palette.border, 1.0));
            ctx.DrawGeometry(&split_geom, brush, 0.75, None);
        }
        if let Some(tr) = &state.activities.transient {
            draw_text(
                ctx,
                brush,
                &formats.glyph,
                &tr.glyph,
                to_rect_f(split_rect),
                state.palette.text_primary,
                state.split_scale.clamp(0.0, 1.0) as f32,
            );
        }
    }

    // 4. Right-click bottom toolbar
    if let Some(tb) = &state.toolbar {
        draw_toolbar(factory, ctx, brush, formats, &state.palette, tb)?;
    }

    Ok(())
}

#[allow(clippy::too_many_arguments)]
fn draw_rounded_aspect_fit_bitmap(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    bmp: &ID2D1Bitmap1,
    container: RectF64,
    radius: f32,
    border_width: f32,
    palette: &ThemePalette,
    alpha: f32,
) {
    let box_d2d = to_rect_f(container);
    let rr = D2D1_ROUNDED_RECT {
        rect: box_d2d,
        radiusX: radius,
        radiusY: radius,
    };
    let px_size = unsafe { bmp.GetPixelSize() };
    let fit_rect = to_rect_f(compute_aspect_fit_rect(
        container,
        px_size.width,
        px_size.height,
    ));

    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
        ctx.FillRoundedRectangle(&rr, brush);
    }

    if let Ok(rr_geom) = unsafe { factory.CreateRoundedRectangleGeometry(&rr) } {
        let mask_geom: ID2D1Geometry = rr_geom.into();
        let mut layer_params = D2D1_LAYER_PARAMETERS1 {
            contentBounds: box_d2d,
            geometricMask: ManuallyDrop::new(Some(mask_geom)),
            maskAntialiasMode: D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
            maskTransform: Matrix3x2::identity(),
            opacity: 1.0,
            opacityBrush: ManuallyDrop::new(None),
            layerOptions: D2D1_LAYER_OPTIONS1_NONE,
        };
        unsafe {
            ctx.PushLayer(&layer_params, None);
            ManuallyDrop::drop(&mut layer_params.geometricMask);
            ManuallyDrop::drop(&mut layer_params.opacityBrush);
            ctx.DrawBitmap(
                bmp,
                Some(&fit_rect),
                alpha,
                D2D1_INTERPOLATION_MODE_LINEAR,
                None,
                None,
            );
            ctx.PopLayer();
        }
    } else {
        unsafe {
            ctx.DrawBitmap(
                bmp,
                Some(&fit_rect),
                alpha,
                D2D1_INTERPOLATION_MODE_LINEAR,
                None,
                None,
            );
        }
    }

    unsafe {
        brush.SetColor(&to_color_f(palette.border, alpha));
        ctx.DrawRoundedRectangle(&rr, brush, border_width, None);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_pill_content(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    dwrite: &IDWriteFactory,
    formats: &TextFormats,
    state: &IslandFrameState,
    thumb: Option<&ID2D1Bitmap1>,
    alpha: f32,
) {
    let Some(main) = state.activities.main() else {
        return;
    };
    let r = state.body_rect;
    let is_clock = main.provider_id == "clock" && !state.rolling_clock_chars.is_empty();

    if is_clock {
        let mut advances: Vec<f32> = Vec::with_capacity(state.rolling_clock_chars.len());
        let mut time_w = 0.0f32;
        let mut buf = [0u8; 4];
        for ch in &state.rolling_clock_chars {
            let s = ch.next.encode_utf8(&mut buf);
            let adv =
                measure_text(dwrite, s, &formats.title).max(if ch.next == ':' { 4.5 } else { 8.0 });
            advances.push(adv);
            time_w += adv;
        }
        let sub = main.subtitle.as_deref().unwrap_or("");
        let sub_w = measure_text(dwrite, sub, &formats.subtitle);
        let gap = if sub.is_empty() { 0.0 } else { 10.0 };
        let total_w = time_w + gap + sub_w;
        let start_x = r.center_x() as f32 - total_w * 0.5;

        // Per-digit rolling clock rendering
        let mut cx = start_x;
        let top = r.top as f32;
        let bot = r.bottom as f32;
        let slide_h = 16.0f32;

        for (idx, ch) in state.rolling_clock_chars.iter().enumerate() {
            let adv = advances[idx];
            if ch.is_rolling() {
                let p = ch.eased_progress() as f32;
                let prev_rect = D2D_RECT_F {
                    left: cx,
                    top: top - slide_h * p,
                    right: cx + adv + 4.0,
                    bottom: bot - slide_h * p,
                };
                let next_rect = D2D_RECT_F {
                    left: cx,
                    top: top + slide_h * (1.0 - p),
                    right: cx + adv + 4.0,
                    bottom: bot + slide_h * (1.0 - p),
                };
                draw_text(
                    ctx,
                    brush,
                    &formats.title,
                    ch.prev.encode_utf8(&mut buf),
                    prev_rect,
                    state.palette.text_primary,
                    alpha * (1.0 - p),
                );
                draw_text(
                    ctx,
                    brush,
                    &formats.title,
                    ch.next.encode_utf8(&mut buf),
                    next_rect,
                    state.palette.text_primary,
                    alpha * p,
                );
            } else {
                draw_text(
                    ctx,
                    brush,
                    &formats.title,
                    ch.next.encode_utf8(&mut buf),
                    D2D_RECT_F {
                        left: cx,
                        top,
                        right: cx + adv + 4.0,
                        bottom: bot,
                    },
                    state.palette.text_primary,
                    alpha,
                );
            }
            cx += adv;
        }

        if !sub.is_empty() {
            let sub_rect = D2D_RECT_F {
                left: start_x + time_w + gap,
                top,
                right: (r.right - 14.0) as f32,
                bottom: bot,
            };
            draw_text(
                ctx,
                brush,
                &formats.subtitle,
                sub,
                sub_rect,
                state.palette.text_secondary,
                alpha,
            );
        }
        return;
    }

    // Generic activity pill (optional thumbnail or glyph + title + optional subtitle)
    let left_pad = 14.0;
    let lead_slot = if main.provider_id == "screenshot"
        && let Some(bmp) = thumb
    {
        let thumb_h = (r.height() - 12.0).clamp(18.0, 26.0);
        let thumb_w = (thumb_h * 1.35).min(34.0);
        let container = RectF64::from_xywh(
            r.left + left_pad - 2.0,
            r.center_y() - thumb_h * 0.5,
            thumb_w,
            thumb_h,
        );
        draw_rounded_aspect_fit_bitmap(
            factory,
            ctx,
            brush,
            bmp,
            container,
            4.0,
            0.75,
            &state.palette,
            alpha,
        );
        thumb_w + 8.0
    } else if !main.glyph.is_empty() {
        let g_rect = D2D_RECT_F {
            left: (r.left + left_pad - 4.0) as f32,
            top: r.top as f32,
            right: (r.left + left_pad + 20.0) as f32,
            bottom: r.bottom as f32,
        };
        draw_text(
            ctx,
            brush,
            &formats.glyph,
            &main.glyph,
            g_rect,
            state.palette.text_primary,
            alpha,
        );
        26.0
    } else {
        0.0
    };

    let text_left = (r.left + left_pad + lead_slot) as f32;
    let text_right = (r.right - 16.0) as f32;
    let text_top = if main.progress.is_some() {
        (r.top - 2.0) as f32
    } else {
        r.top as f32
    };
    let text_bottom = if main.progress.is_some() {
        (r.bottom - 4.0) as f32
    } else {
        r.bottom as f32
    };
    if let Some(sub) = main.subtitle.as_deref().filter(|s| !s.is_empty()) {
        let title_rect = D2D_RECT_F {
            left: text_left,
            top: text_top,
            right: text_right,
            bottom: text_bottom,
        };
        let label = format!("{}  ·  {}", main.title, sub);
        draw_text(
            ctx,
            brush,
            &formats.title,
            &label,
            title_rect,
            state.palette.text_primary,
            alpha,
        );
    } else {
        draw_text(
            ctx,
            brush,
            &formats.title,
            &main.title,
            D2D_RECT_F {
                left: text_left,
                top: text_top,
                right: text_right,
                bottom: text_bottom,
            },
            state.palette.text_primary,
            alpha,
        );
    }

    if let Some(progress) = main.progress
        && r.width() > 48.0
    {
        let bar_left = (r.left + 16.0) as f32;
        let bar_right = (r.right - 16.0) as f32;
        let track = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: bar_left,
                top: (r.bottom - 5.5) as f32,
                right: bar_right,
                bottom: (r.bottom - 3.0) as f32,
            },
            radiusX: 1.25,
            radiusY: 1.25,
        };
        let fill_w = (bar_right - bar_left).max(0.0) * progress.clamp(0.0, 1.0) as f32;
        let fill = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                right: bar_left + fill_w,
                ..track.rect
            },
            ..track
        };
        unsafe {
            brush.SetColor(&to_color_f(state.palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track, brush);
            if fill_w > 0.5 {
                brush.SetColor(&to_color_f(state.palette.accent, alpha));
                ctx.FillRoundedRectangle(&fill, brush);
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_expanded_content(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    formats: &TextFormats,
    state: &IslandFrameState,
    thumb: Option<&ID2D1Bitmap1>,
    alpha: f32,
) {
    let r = state.body_rect;
    if let Some(clk) = &state.expanded_clock {
        let left_x = (r.left + 26.0) as f32;
        let right_x = (r.right - 26.0) as f32;

        draw_text(
            ctx,
            brush,
            &formats.clock_big,
            &clk.time_hms,
            D2D_RECT_F {
                left: left_x,
                top: (r.top + 26.0) as f32,
                right: left_x + 220.0,
                bottom: (r.top + 78.0) as f32,
            },
            state.palette.text_primary,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            &formats.subtitle,
            &clk.date_text,
            D2D_RECT_F {
                left: left_x,
                top: (r.top + 82.0) as f32,
                right: left_x + 220.0,
                bottom: (r.top + 110.0) as f32,
            },
            state.palette.text_secondary,
            alpha,
        );

        // Right-hand UTC offset pill + system timezone name
        let pill_rect = D2D_RECT_F {
            left: right_x - 92.0,
            top: (r.top + 38.0) as f32,
            right: right_x,
            bottom: (r.top + 66.0) as f32,
        };
        let rr = D2D1_ROUNDED_RECT {
            rect: pill_rect,
            radiusX: 14.0,
            radiusY: 14.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(state.palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(state.palette.toolbar_card_stroke, alpha));
            ctx.DrawRoundedRectangle(&rr, brush, 0.75, None);
        }
        draw_text(
            ctx,
            brush,
            &formats.badge,
            &clk.utc_offset,
            pill_rect,
            state.palette.text_primary,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            &formats.caption,
            &clk.zone_name,
            D2D_RECT_F {
                left: right_x - 160.0,
                top: (r.top + 80.0) as f32,
                right: right_x,
                bottom: (r.top + 108.0) as f32,
            },
            state.palette.text_muted,
            alpha,
        );
        return;
    }

    let Some(main) = state.activities.main() else {
        return;
    };
    if main.provider_id == "screenshot"
        && let Some(bmp) = thumb
    {
        let preview_container = RectF64::from_xywh(
            r.left + 22.0,
            r.top + 22.0,
            140.0,
            (r.height() - 44.0).max(16.0),
        );
        draw_rounded_aspect_fit_bitmap(
            factory,
            ctx,
            brush,
            bmp,
            preview_container,
            8.0,
            0.9,
            &state.palette,
            alpha,
        );

        let text_left = preview_container.right as f32 + 16.0;
        let text_right = (r.right - 22.0) as f32;
        draw_text(
            ctx,
            brush,
            &formats.title,
            &main.title,
            D2D_RECT_F {
                left: text_left,
                top: (r.top + 28.0) as f32,
                right: text_right,
                bottom: (r.top + 56.0) as f32,
            },
            state.palette.text_primary,
            alpha,
        );
        if let Some(sub) = main.subtitle.as_deref() {
            draw_text(
                ctx,
                brush,
                &formats.subtitle,
                sub,
                D2D_RECT_F {
                    left: text_left,
                    top: (r.top + 60.0) as f32,
                    right: text_right,
                    bottom: (r.top + 86.0) as f32,
                },
                state.palette.text_secondary,
                alpha,
            );
        }
        return;
    }

    draw_text(
        ctx,
        brush,
        &formats.title,
        &main.title,
        D2D_RECT_F {
            left: (r.left + 26.0) as f32,
            top: (r.top + 28.0) as f32,
            right: (r.right - 26.0) as f32,
            bottom: (r.top + 60.0) as f32,
        },
        state.palette.text_primary,
        alpha,
    );
    if let Some(sub) = main.subtitle.as_deref() {
        draw_text(
            ctx,
            brush,
            &formats.subtitle,
            sub,
            D2D_RECT_F {
                left: (r.left + 26.0) as f32,
                top: (r.top + 64.0) as f32,
                right: (r.right - 26.0) as f32,
                bottom: (r.top + 96.0) as f32,
            },
            state.palette.text_secondary,
            alpha,
        );
    }
    if let Some(progress) = main.progress {
        let track = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: (r.left + 26.0) as f32,
                top: (r.bottom - 28.0) as f32,
                right: (r.right - 26.0) as f32,
                bottom: (r.bottom - 22.0) as f32,
            },
            radiusX: 3.0,
            radiusY: 3.0,
        };
        let fill_w = (track.rect.right - track.rect.left) * progress.clamp(0.0, 1.0) as f32;
        let fill = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                right: track.rect.left + fill_w,
                ..track.rect
            },
            ..track
        };
        unsafe {
            brush.SetColor(&to_color_f(state.palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track, brush);
            brush.SetColor(&to_color_f(state.palette.accent, alpha));
            ctx.FillRoundedRectangle(&fill, brush);
        }
    }
}

fn draw_toolbar(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    formats: &TextFormats,
    palette: &ThemePalette,
    tb: &crate::ToolbarRenderState,
) -> Result<(), RenderError> {
    let alpha = tb.opacity.clamp(0.0, 1.0) as f32;
    if alpha <= 0.01 {
        return Ok(());
    }

    let mut prev_transform = Matrix3x2::identity();
    unsafe { ctx.GetTransform(&mut prev_transform) };
    let scale = tb.scale.clamp(0.5, 1.25) as f32;
    let applied_scale = (scale - 1.0).abs() > 1e-4;
    if applied_scale {
        let center = Vector2 {
            X: tb.shell_rect.center_x() as f32,
            Y: tb.shell_rect.center_y() as f32,
        };
        let scaled = Matrix3x2::scale_around(scale, scale, center) * prev_transform;
        unsafe { ctx.SetTransform(&scaled) };
    }

    let res = (|| -> Result<(), RenderError> {
        // Subtle 2px offset shadow without Gaussian blur (matches docs/DESIGN.md).
        let shadow_rect = RectF64::from_xywh(
            tb.shell_rect.left - 1.0,
            tb.shell_rect.top + 1.0,
            tb.shell_rect.width() + 2.0,
            tb.shell_rect.height() + 2.0,
        );
        let shadow_geom =
            create_squircle_geometry(factory, shadow_rect, TOOLBAR_SHELL_RADIUS + 1.0)?;
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 60), alpha));
            ctx.FillGeometry(&shadow_geom, brush, None);
        }

        let shell_geom = create_squircle_geometry(factory, tb.shell_rect, TOOLBAR_SHELL_RADIUS)?;
        unsafe {
            brush.SetColor(&to_color_f(palette.surface, alpha));
            ctx.FillGeometry(&shell_geom, brush, None);
            brush.SetColor(&to_color_f(palette.border, alpha));
            ctx.DrawGeometry(&shell_geom, brush, 0.5, None);
        }

        for btn in &tb.buttons {
            let rr = D2D1_ROUNDED_RECT {
                rect: to_rect_f(btn.rect),
                radiusX: TOOLBAR_BUTTON_RADIUS as f32,
                radiusY: TOOLBAR_BUTTON_RADIUS as f32,
            };
            let fill = if btn.active {
                palette.toolbar_card_fill_active
            } else if btn.hovered && !btn.disabled {
                palette.toolbar_card_fill_hover
            } else {
                palette.toolbar_card_fill
            };
            let stroke = if btn.active {
                palette.toolbar_card_stroke_active
            } else {
                palette.toolbar_card_stroke
            };
            let glyph_color = if btn.disabled {
                palette.toolbar_glyph_disabled
            } else if btn.active {
                palette.toolbar_glyph_active
            } else {
                palette.toolbar_glyph_idle
            };

            unsafe {
                brush.SetColor(&to_color_f(fill, alpha));
                ctx.FillRoundedRectangle(&rr, brush);
                brush.SetColor(&to_color_f(stroke, alpha));
                ctx.DrawRoundedRectangle(&rr, brush, 1.0, None);
            }
            draw_text(
                ctx,
                brush,
                &formats.toolbar_glyph,
                &btn.glyph,
                to_rect_f(btn.rect),
                glyph_color,
                alpha,
            );
        }
        Ok(())
    })();

    if applied_scale {
        unsafe { ctx.SetTransform(&prev_transform) };
    }
    res
}

fn draw_text(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    format: &IDWriteTextFormat,
    text: &str,
    rect: D2D_RECT_F,
    color: Rgba,
    alpha_mul: f32,
) {
    let utf16 = to_utf16(text);
    unsafe {
        brush.SetColor(&to_color_f(color, alpha_mul));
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
