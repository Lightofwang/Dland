//! Direct2D 1.1 + DirectWrite drawing routines for G3 squircle, Dot/Pill/Expanded views,
//! per-digit rolling clock, Split circle, concentric right-click toolbar, M4 media (album art,
//! GPU directional horizontal blur, 8-bar FFT spectrum, lyrics), privacy dots, shelf, weather,
//! and power cards.

use std::collections::HashMap;
use std::mem::ManuallyDrop;

use dland_core::annotation::Rgba;
use dland_core::config::SystemMonitorCapsuleMetric;
use dland_core::island_state::{TOOLBAR_BUTTON_RADIUS, TOOLBAR_SHELL_RADIUS};
use dland_core::squircle::{PathCmd, RectF64, build_squircle};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D_RECT_F, D2D_SIZE_F, D2D1_COLOR_F, D2D1_FIGURE_BEGIN_FILLED, D2D1_FIGURE_END_CLOSED,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1_ANTIALIAS_MODE_PER_PRIMITIVE, D2D1_ARC_SEGMENT, D2D1_ARC_SIZE_LARGE, D2D1_ARC_SIZE_SMALL,
    D2D1_DRAW_TEXT_OPTIONS_CLIP, D2D1_ELLIPSE, D2D1_INTERPOLATION_MODE_LINEAR,
    D2D1_LAYER_OPTIONS1_NONE, D2D1_LAYER_PARAMETERS1, D2D1_ROUNDED_RECT,
    D2D1_SWEEP_DIRECTION_CLOCKWISE, D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE, ID2D1Bitmap1,
    ID2D1DeviceContext, ID2D1Factory1, ID2D1Geometry, ID2D1PathGeometry, ID2D1SolidColorBrush,
};
use windows::Win32::Graphics::DirectWrite::IDWriteFactory;
use windows_numerics::{Matrix3x2, Vector2};

use crate::cache::{
    BoundedGeometryCache, BoundedTextLayoutCache, CLOCK_COLON_MIN_ADVANCE, CLOCK_DIGIT_MIN_ADVANCE,
    ClockGlyphWidths, SquircleCacheKey, TEXT_MEASURE_MAX_HEIGHT, TEXT_MEASURE_MAX_WIDTH,
    TextFormatId, compute_bitmap_brush_transform, needs_island_geometric_mask,
};
use crate::dcomp_backend::{
    CachedBitmap, CachedTextLayout, TextFormats, create_cached_text_layout,
};
use crate::draw_layout::{
    PillLeadSlot, RectF32, RoundedRectF32, compute_agy_context_bar_layout,
    compute_agy_secondary_strip_layout, compute_agy_status_pill_style, compute_pill_content_layout,
    compute_power_panel_visual, compute_privacy_dots_layout, compute_privacy_dots_reserve,
    compute_rolling_clock_layout, compute_spectrum_bars_layout, compute_toolbar_tooltip_rect,
    compute_trend_polyline_points, compute_weather_precip_bars, format_agy_header_text,
    format_pill_label,
};
use crate::{
    IslandFrameState, MediaRenderView, PowerRenderView, PrivacyDotsView, RenderError,
    ScreenshotGalleryView, ShelfRenderView, SystemMonitorRenderView, ThemePalette,
    WeatherRenderView, compute_aspect_fit_rect, compute_cover_blur_transform,
    compute_media_controls_layout, compute_power_panel_layout, compute_screenshot_gallery_layout,
    compute_scroll_thumb, compute_shelf_panel_layout, compute_system_monitor_panel_layout,
    compute_weather_panel_layout,
};

fn to_color_f(c: Rgba, alpha_mul: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: c.r as f32 / 255.0,
        g: c.g as f32 / 255.0,
        b: c.b as f32 / 255.0,
        a: (c.a as f32 / 255.0) * alpha_mul.clamp(0.0, 1.0),
    }
}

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

fn to_rect_f(r: RectF64) -> D2D_RECT_F {
    D2D_RECT_F {
        left: r.left as f32,
        top: r.top as f32,
        right: r.right as f32,
        bottom: r.bottom as f32,
    }
}

/// Single-threaded borrowed text rendering context carrying the bounded DirectWrite layout
/// cache, reusable UTF-16 scratch buffer, and precomputed rolling-clock glyph widths.
pub(crate) struct TextDrawContext<'a> {
    pub dwrite: &'a IDWriteFactory,
    pub formats: &'a TextFormats,
    pub cache: &'a mut BoundedTextLayoutCache<CachedTextLayout>,
    pub utf16_scratch: &'a mut Vec<u16>,
    pub clock_widths: &'a ClockGlyphWidths,
}

fn measure_text(text_ctx: &mut TextDrawContext<'_>, format_id: TextFormatId, text: &str) -> f32 {
    if text.is_empty() {
        return 0.0;
    }
    let dwrite = text_ctx.dwrite;
    let format = text_ctx.formats.get(format_id);
    let scratch = &mut *text_ctx.utf16_scratch;
    match text_ctx.cache.with_or_try_insert(
        format_id,
        TEXT_MEASURE_MAX_WIDTH,
        TEXT_MEASURE_MAX_HEIGHT,
        text,
        |w, h| create_cached_text_layout(dwrite, format, scratch, text, w, h),
        |cached| cached.metrics.widthIncludingTrailingWhitespace.ceil(),
    ) {
        Ok(width) => width,
        Err(_) => (text.chars().count() as f32) * 8.5,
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

/// Returns an origin-aligned `(0, 0, width, height)` squircle geometry from the bounded LRU cache.
fn get_cached_squircle(
    factory: &ID2D1Factory1,
    cache: &mut BoundedGeometryCache<ID2D1PathGeometry>,
    rect: RectF64,
    radius: f64,
) -> Result<ID2D1PathGeometry, RenderError> {
    let origin_rect = RectF64::from_xywh(0.0, 0.0, rect.width(), rect.height());
    let Some(key) = SquircleCacheKey::from_rect_radius(rect, radius) else {
        return create_squircle_geometry(factory, origin_rect, radius);
    };
    cache.get_or_try_insert(key, || {
        create_squircle_geometry(factory, origin_rect, radius)
    })
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn draw_island(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    state: &IslandFrameState,
    squircle_cache: &mut BoundedGeometryCache<ID2D1PathGeometry>,
    thumb: Option<&CachedBitmap>,
    cover: Option<&CachedBitmap>,
    blurred_cover: Option<&ID2D1Bitmap1>,
    gallery_thumbs: &HashMap<u64, CachedBitmap>,
) -> Result<(), RenderError> {
    let transparent = D2D1_COLOR_F {
        r: 0.0,
        g: 0.0,
        b: 0.0,
        a: 0.0,
    };
    unsafe { ctx.Clear(Some(&transparent)) };

    // 1. Soft outer ambient halo during absorption pulse or drag-drop hover.
    let body_geom = get_cached_squircle(
        factory,
        squircle_cache,
        state.body_rect,
        state.corner_radius,
    )?;
    let body_translation =
        Matrix3x2::translation(state.body_rect.left as f32, state.body_rect.top as f32);
    let abs_p = state.absorption_pulse.clamp(0.0, 1.0) as f32;
    let drop_g = state.drop_hover_glow.clamp(0.0, 1.0) as f32;
    let morph_e = state.morph_energy.clamp(0.0, 1.0) as f32;

    let mut base_xf = Matrix3x2::identity();
    unsafe {
        ctx.GetTransform(&mut base_xf);
        let translated = body_translation * base_xf;
        ctx.SetTransform(&translated);
    }

    if abs_p > 0.01 {
        let halo_e = abs_p * abs_p;
        unsafe {
            brush.SetColor(&to_color_f(state.absorption_color, 0.28 * halo_e));
            ctx.DrawGeometry(&body_geom, brush, 6.5 * halo_e + 1.5, None);
        }
    }
    if drop_g > 0.01 {
        let drop_accent = Rgba::rgb(0x10, 0xE8, 0x8A);
        unsafe {
            brush.SetColor(&to_color_f(drop_accent, 0.24 * drop_g));
            ctx.DrawGeometry(&body_geom, brush, 5.5 * drop_g, None);
        }
    }

    // Main G3 squircle body fill + border
    unsafe {
        brush.SetColor(&to_color_f(state.palette.surface, 1.0));
        ctx.FillGeometry(&body_geom, brush, None);
        brush.SetColor(&to_color_f(state.palette.border, 1.0));
        ctx.DrawGeometry(&body_geom, brush, 0.75, None);
        ctx.SetTransform(&base_xf);
    }

    // 2. Content drawn inside the G3 body geometry (geometric mask layer enabled only on demand)
    let alpha = state.content_opacity.clamp(0.0, 1.0) as f32;
    if !state.dot_mode && alpha > 0.02 {
        let use_geometric_mask = needs_island_geometric_mask(state, blurred_cover.is_some());
        if use_geometric_mask {
            let mask_geom: ID2D1Geometry = body_geom.clone().into();
            let mut layer_params = D2D1_LAYER_PARAMETERS1 {
                contentBounds: to_rect_f(state.body_rect),
                geometricMask: ManuallyDrop::new(Some(mask_geom)),
                maskAntialiasMode: D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
                maskTransform: body_translation,
                opacity: 1.0,
                opacityBrush: ManuallyDrop::new(None),
                layerOptions: D2D1_LAYER_OPTIONS1_NONE,
            };
            unsafe {
                ctx.PushLayer(&layer_params, None);
                ManuallyDrop::drop(&mut layer_params.geometricMask);
                ManuallyDrop::drop(&mut layer_params.opacityBrush);
            }
        }

        // Subtle liquid-glass top rim specular highlight (brightens gently during morphs).
        let sheen_alpha = if state.palette.is_light {
            0.22 + 0.18 * morph_e
        } else {
            0.10 + 0.16 * morph_e
        };
        let top_sheen_y = (state.body_rect.top + 1.0) as f32;
        let inset = (state.corner_radius * 0.75).min(state.body_rect.width() * 0.35) as f32;
        if state.body_rect.width() as f32 > inset * 2.0 + 8.0 {
            unsafe {
                brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), sheen_alpha));
                ctx.DrawLine(
                    Vector2 {
                        X: state.body_rect.left as f32 + inset,
                        Y: top_sheen_y,
                    },
                    Vector2 {
                        X: state.body_rect.right as f32 - inset,
                        Y: top_sheen_y,
                    },
                    brush,
                    1.0,
                    None,
                );
            }
        }

        // Inner bottom-center radial bloom where the flying S-curve card enters the island.
        if abs_p > 0.01 {
            let bloom_ease = 1.0 - abs_p;
            let bx = state.body_rect.center_x() as f32;
            let by = state.body_rect.bottom as f32;
            let rx = 34.0 + (state.body_rect.width() as f32 * 0.48) * bloom_ease;
            let ry = 18.0 + (state.body_rect.height() as f32 * 0.65) * bloom_ease;
            unsafe {
                brush.SetColor(&to_color_f(state.absorption_color, 0.32 * abs_p * abs_p));
                ctx.FillEllipse(
                    &D2D1_ELLIPSE {
                        point: Vector2 { X: bx, Y: by },
                        radiusX: rx,
                        radiusY: ry,
                    },
                    brush,
                );
            }
        }

        let t = state.expand_progress.clamp(0.0, 1.0) as f32;
        let smoothstep = |x: f32, e0: f32, e1: f32| -> f32 {
            let u = ((x - e0) / (e1 - e0)).clamp(0.0, 1.0);
            u * u * (3.0 - 2.0 * u)
        };
        // Snappy, liquid crossfade tuned to the upgraded high-stiffness springs.
        let pill_alpha = alpha * (1.0 - smoothstep(t, 0.03, 0.28));
        let exp_ease = smoothstep(t, 0.16, 0.72);
        let exp_alpha = alpha * exp_ease;

        if pill_alpha > 0.02 {
            draw_pill_content(ctx, brush, text_ctx, state, thumb, cover, pill_alpha);
        }
        if exp_alpha > 0.02 {
            let mut prev_xf = Matrix3x2::identity();
            let apply_morph_xf = exp_ease < 0.999;
            if apply_morph_xf {
                unsafe { ctx.GetTransform(&mut prev_xf) };
                let s = 0.95 + 0.05 * exp_ease;
                let dy = (1.0 - exp_ease) * -6.0;
                let px = state.body_rect.center_x() as f32;
                let py = (state.body_rect.top + 14.0) as f32;
                let xf = Matrix3x2::translation(-px, -py)
                    * Matrix3x2::scale(s, s)
                    * Matrix3x2::translation(px, py + dy)
                    * prev_xf;
                unsafe { ctx.SetTransform(&xf) };
            }
            draw_expanded_content(
                ctx,
                brush,
                text_ctx,
                state,
                thumb,
                cover,
                blurred_cover,
                gallery_thumbs,
                exp_alpha,
            );
            if apply_morph_xf {
                unsafe { ctx.SetTransform(&prev_xf) };
            }
        }

        // Inviting glowing drop-zone banner when dragging files over the island.
        if drop_g > 0.02 {
            let drop_accent = Rgba::rgb(0x10, 0xE8, 0x8A);
            let overlay_fill = if state.palette.is_light {
                Rgba::rgba(0xEC, 0xFD, 0xF5, 224)
            } else {
                Rgba::rgba(0x06, 0x24, 0x1A, 224)
            };
            unsafe {
                brush.SetColor(&to_color_f(overlay_fill, drop_g * 0.92));
                ctx.FillRectangle(&to_rect_f(state.body_rect), brush);
            }
            let r = state.body_rect;
            let inner_rr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: (r.left + 8.0) as f32,
                    top: (r.top + 8.0) as f32,
                    right: (r.right - 8.0) as f32,
                    bottom: (r.bottom - 8.0) as f32,
                },
                radiusX: (state.corner_radius - 6.0).max(8.0) as f32,
                radiusY: (state.corner_radius - 6.0).max(8.0) as f32,
            };
            unsafe {
                brush.SetColor(&to_color_f(drop_accent, drop_g * 0.85));
                ctx.DrawRoundedRectangle(&inner_rr, brush, 1.5, None);
            }
            let icon_y = if r.height() > 70.0 {
                (r.center_y() - 28.0) as f32
            } else {
                r.top as f32
            };
            if r.height() > 70.0 {
                draw_text(
                    ctx,
                    brush,
                    text_ctx,
                    TextFormatId::ToolbarGlyph,
                    "\u{E896}",
                    D2D_RECT_F {
                        left: r.left as f32,
                        top: icon_y,
                        right: r.right as f32,
                        bottom: icon_y + 26.0,
                    },
                    drop_accent,
                    drop_g,
                );
                draw_text(
                    ctx,
                    brush,
                    text_ctx,
                    TextFormatId::Badge,
                    &state.drop_hover_label,
                    D2D_RECT_F {
                        left: (r.left + 16.0) as f32,
                        top: icon_y + 28.0,
                        right: (r.right - 16.0) as f32,
                        bottom: icon_y + 52.0,
                    },
                    state.palette.text_primary,
                    drop_g,
                );
            } else {
                draw_text(
                    ctx,
                    brush,
                    text_ctx,
                    TextFormatId::Badge,
                    &state.drop_hover_label,
                    to_rect_f(r),
                    drop_accent,
                    drop_g,
                );
            }
        }

        // Privacy indicator dots (mic=orange, webcam=green) drawn inside the island body.
        if state.privacy_dots.any() && drop_g < 0.5 {
            draw_privacy_dots(
                ctx,
                brush,
                state.body_rect,
                state.privacy_dots,
                t > 0.45,
                alpha,
            );
        }

        if use_geometric_mask {
            unsafe { ctx.PopLayer() };
        }
    } else if state.dot_mode && state.privacy_dots.any() {
        draw_privacy_dots(ctx, brush, state.body_rect, state.privacy_dots, false, 1.0);
    }

    // Crisp illuminated accent rim stroke on absorption or drag-drop hover.
    if abs_p > 0.01 || drop_g > 0.01 {
        let mut rim_prev_xf = Matrix3x2::identity();
        unsafe {
            ctx.GetTransform(&mut rim_prev_xf);
            let translated = body_translation * rim_prev_xf;
            ctx.SetTransform(&translated);
            if abs_p > 0.01 {
                brush.SetColor(&to_color_f(state.absorption_color, 0.92 * abs_p));
                ctx.DrawGeometry(&body_geom, brush, 1.8 * abs_p + 0.4, None);
            } else {
                brush.SetColor(&to_color_f(Rgba::rgb(0x10, 0xE8, 0x8A), 0.92 * drop_g));
                ctx.DrawGeometry(&body_geom, brush, 1.6, None);
            }
            ctx.SetTransform(&rim_prev_xf);
        }
    }

    // 3. Split transient circle
    if let Some(split_rect) = state.split_rect {
        let split_r = split_rect.width() * 0.5;
        let split_geom = get_cached_squircle(factory, squircle_cache, split_rect, split_r)?;
        let mut split_prev_xf = Matrix3x2::identity();
        unsafe {
            ctx.GetTransform(&mut split_prev_xf);
            let translated = Matrix3x2::translation(split_rect.left as f32, split_rect.top as f32)
                * split_prev_xf;
            ctx.SetTransform(&translated);
            brush.SetColor(&to_color_f(state.palette.surface, 1.0));
            ctx.FillGeometry(&split_geom, brush, None);
            if state.hovered_split {
                brush.SetColor(&to_color_f(state.palette.toolbar_card_fill_hover, 1.0));
                ctx.FillGeometry(&split_geom, brush, None);
            }
            let (border_color, stroke_w) = if state.hovered_split {
                (state.palette.toolbar_card_stroke_active, 1.0)
            } else {
                (state.palette.border, 0.75)
            };
            brush.SetColor(&to_color_f(border_color, 1.0));
            ctx.DrawGeometry(&split_geom, brush, stroke_w, None);
            ctx.SetTransform(&split_prev_xf);
        }
        if let Some(tr) = &state.activities.transient {
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Glyph,
                &tr.glyph,
                to_rect_f(split_rect),
                state.palette.text_primary,
                state.split_scale.clamp(0.0, 1.0) as f32,
            );
        }
    }

    // 4. Right-click bottom toolbar
    if let Some(tb) = &state.toolbar {
        draw_toolbar(
            factory,
            ctx,
            brush,
            text_ctx,
            &state.palette,
            squircle_cache,
            tb,
        )?;
    }

    Ok(())
}

/// Draws iOS/Shima-style orange (mic) & green (camera) privacy dots inside the island capsule.
fn draw_privacy_dots(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    body: RectF64,
    dots: PrivacyDotsView,
    expanded: bool,
    alpha: f32,
) {
    for dot in compute_privacy_dots_layout(body, dots, expanded) {
        unsafe {
            brush.SetColor(&to_color_f(dot.color, alpha));
            ctx.FillEllipse(
                &D2D1_ELLIPSE {
                    point: Vector2 {
                        X: dot.cx,
                        Y: dot.cy,
                    },
                    radiusX: dot.radius,
                    radiusY: dot.radius,
                },
                brush,
            );
        }
    }
}

/// Draws 8-bar real-time FFT spectrum bars inside `rect` with `accent` color.
fn draw_spectrum_bars(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    rect: RectF64,
    bars: &[f32; 8],
    accent: Rgba,
    alpha: f32,
) {
    let layout = compute_spectrum_bars_layout(rect, bars);
    unsafe {
        brush.SetColor(&to_color_f(accent, alpha));
    }
    for bar in layout {
        let rr = to_d2d_rounded_rect(bar);
        unsafe {
            ctx.FillRoundedRectangle(&rr, brush);
        }
    }
}

/// Draws the pre-rendered horizontal directional blur ambient glow from album cover art
/// directly with `glow_opacity` and `compute_cover_blur_transform` (zero per-frame effect or layer).
fn draw_horizontal_blur_backdrop(
    ctx: &ID2D1DeviceContext,
    blurred_cover_bmp: &ID2D1Bitmap1,
    body: RectF64,
    is_light: bool,
    alpha: f32,
) {
    let glow_opacity = (if is_light { 0.14 } else { 0.24 }) * alpha;
    if glow_opacity <= 0.001 {
        return;
    }

    let mut prev_transform = Matrix3x2::identity();
    unsafe {
        ctx.GetTransform(&mut prev_transform);
        let sz = blurred_cover_bmp.GetPixelSize();
        let xf = compute_cover_blur_transform(body, sz.width, sz.height);
        // Row-vector order (`p * Scale * Translation * Prev`) keeps body.left/top unscaled.
        let xform = Matrix3x2::scale(xf.scale_x, xf.scale_y)
            * Matrix3x2::translation(xf.tx, xf.ty)
            * prev_transform;
        ctx.SetTransform(&xform);
        ctx.DrawBitmap(
            blurred_cover_bmp,
            None,
            glow_opacity,
            D2D1_INTERPOLATION_MODE_LINEAR,
            None,
            None,
        );
        ctx.SetTransform(&prev_transform);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_rounded_aspect_fit_bitmap(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    cached: &CachedBitmap,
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
    let px_size = unsafe { cached.bitmap.GetPixelSize() };
    let fit = compute_aspect_fit_rect(container, px_size.width, px_size.height);
    let fit_rect = to_rect_f(fit);

    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
        ctx.FillRoundedRectangle(&rr, brush);
    }

    if fit.width() > 0.0 && fit.height() > 0.0 && alpha > 0.001 {
        if let Some(bmp_brush) = cached.brush.as_ref() {
            let xf = compute_bitmap_brush_transform(fit, px_size.width, px_size.height);
            let brush_xf =
                Matrix3x2::scale(xf.scale_x, xf.scale_y) * Matrix3x2::translation(xf.tx, xf.ty);
            unsafe {
                bmp_brush.SetTransform(&brush_xf);
                bmp_brush.SetOpacity(alpha);
                // Clip to `fit_rect` so letterboxed bars keep `toolbar_card_fill_active`
                // without `D2D1_EXTEND_MODE_CLAMP` edge bleeding, while `FillRoundedRectangle`
                // rounds any corners intersected by `fit_rect` without a nested `PushLayer`.
                ctx.PushAxisAlignedClip(&fit_rect, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
                ctx.FillRoundedRectangle(&rr, bmp_brush);
                ctx.PopAxisAlignedClip();
            }
        } else {
            unsafe {
                ctx.PushAxisAlignedClip(&fit_rect, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
                ctx.DrawBitmap(
                    &cached.bitmap,
                    Some(&fit_rect),
                    alpha,
                    D2D1_INTERPOLATION_MODE_LINEAR,
                    None,
                    None,
                );
                ctx.PopAxisAlignedClip();
            }
        }
    }

    unsafe {
        brush.SetColor(&to_color_f(palette.border, alpha));
        ctx.DrawRoundedRectangle(&rr, brush, border_width, None);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_pill_content(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    state: &IslandFrameState,
    thumb: Option<&CachedBitmap>,
    cover: Option<&CachedBitmap>,
    alpha: f32,
) {
    let Some(main) = state.activities.main() else {
        return;
    };
    let r = state.body_rect;
    let dots_reserve = compute_privacy_dots_reserve(state.privacy_dots);
    let is_clock = main.provider_id == "clock" && !state.rolling_clock_chars.is_empty();

    if is_clock {
        let mut stack_advances = [0.0f32; 16];
        let mut heap_advances: Vec<f32> = Vec::new();
        let len = state.rolling_clock_chars.len();
        if len > stack_advances.len() {
            heap_advances.resize(len, 0.0);
        }
        let advances: &mut [f32] = if len <= stack_advances.len() {
            &mut stack_advances[..len]
        } else {
            &mut heap_advances[..]
        };

        let mut buf = [0u8; 4];
        for (idx, ch) in state.rolling_clock_chars.iter().enumerate() {
            advances[idx] = text_ctx
                .clock_widths
                .advance_for(ch.next)
                .unwrap_or_else(|| {
                    let s = ch.next.encode_utf8(&mut buf);
                    measure_text(text_ctx, TextFormatId::Title, s).max(if ch.next == ':' {
                        CLOCK_COLON_MIN_ADVANCE
                    } else {
                        CLOCK_DIGIT_MIN_ADVANCE
                    })
                });
        }
        let sub = main.subtitle.as_deref().unwrap_or("");
        let sub_w = measure_text(text_ctx, TextFormatId::Subtitle, sub);
        let clock_layout = compute_rolling_clock_layout(
            r,
            &state.rolling_clock_chars,
            advances,
            sub_w,
            !sub.is_empty(),
            dots_reserve,
            alpha,
        );

        for glyph in clock_layout.glyphs {
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Title,
                glyph.ch.encode_utf8(&mut buf),
                to_d2d_rect(glyph.rect),
                state.palette.text_primary,
                glyph.alpha,
            );
        }

        if let Some(sub_rect) = clock_layout.subtitle_rect {
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Subtitle,
                sub,
                to_d2d_rect(sub_rect),
                state.palette.text_secondary,
                alpha,
            );
        }
        return;
    }

    // Generic / Media / Screenshot activity pill
    let media_is_playing = state.media_view.as_ref().is_some_and(|mv| mv.is_playing);
    let layout = compute_pill_content_layout(
        r,
        &main.provider_id,
        thumb.is_some(),
        cover.is_some(),
        !main.glyph.is_empty(),
        media_is_playing,
        state.privacy_dots,
        main.progress,
    );

    match layout.lead_slot {
        PillLeadSlot::ScreenshotThumb(container) => {
            if let Some(bmp) = thumb {
                draw_rounded_aspect_fit_bitmap(
                    ctx,
                    brush,
                    bmp,
                    container,
                    4.0,
                    0.75,
                    &state.palette,
                    alpha,
                );
            }
        }
        PillLeadSlot::MediaCover(container) => {
            if let Some(bmp) = cover {
                draw_rounded_aspect_fit_bitmap(
                    ctx,
                    brush,
                    bmp,
                    container,
                    5.0,
                    0.75,
                    &state.palette,
                    alpha,
                );
            }
        }
        PillLeadSlot::Glyph(g_rect) => {
            let glyph_color = main.accent_color.unwrap_or(state.palette.text_primary);
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Glyph,
                &main.glyph,
                to_d2d_rect(g_rect),
                glyph_color,
                alpha,
            );
        }
        PillLeadSlot::None => {}
    }

    if let Some(spec_rect) = layout.spectrum_rect
        && let Some(mv) = &state.media_view
    {
        draw_spectrum_bars(ctx, brush, spec_rect, &mv.spectrum_bars, mv.accent, alpha);
    }

    let label = format_pill_label(&main.title, main.subtitle.as_deref());
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &label,
        to_d2d_rect(layout.text_rect),
        state.palette.text_primary,
        alpha,
    );

    if let Some(bar) = layout.progress_bar {
        let track = to_d2d_rounded_rect(bar.track);
        let bar_accent = main.accent_color.unwrap_or(state.palette.accent);
        unsafe {
            brush.SetColor(&to_color_f(state.palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track, brush);
            if let Some(fill) = bar.fill {
                let fill_rr = to_d2d_rounded_rect(fill);
                brush.SetColor(&to_color_f(bar_accent, alpha));
                ctx.FillRoundedRectangle(&fill_rr, brush);
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_expanded_content(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    state: &IslandFrameState,
    thumb: Option<&CachedBitmap>,
    cover: Option<&CachedBitmap>,
    blurred_cover: Option<&ID2D1Bitmap1>,
    gallery_thumbs: &HashMap<u64, CachedBitmap>,
    alpha: f32,
) {
    let r = state.body_rect;

    if let Some(gallery) = &state.screenshot_gallery_view {
        draw_expanded_screenshot_gallery(
            ctx,
            brush,
            text_ctx,
            &state.palette,
            r,
            gallery,
            gallery_thumbs,
            alpha,
        );
        return;
    }

    if let Some(shelf) = &state.shelf_view {
        draw_expanded_shelf(ctx, brush, text_ctx, &state.palette, r, shelf, alpha);
        return;
    }

    if let Some(weather) = &state.weather_view {
        draw_expanded_weather(ctx, brush, text_ctx, &state.palette, r, weather, alpha);
        return;
    }

    if let Some(power) = &state.power_view {
        draw_expanded_power(ctx, brush, text_ctx, &state.palette, r, power, alpha);
        return;
    }

    if let Some(sysmon) = &state.system_monitor_view {
        draw_expanded_system_monitor(ctx, brush, text_ctx, &state.palette, r, sysmon, alpha);
        return;
    }

    if let Some(agy) = &state.agy_view {
        draw_expanded_agy(ctx, brush, text_ctx, &state.palette, r, agy, alpha);
        return;
    }

    if state.show_expanded_media
        && let Some(media) = &state.media_view
    {
        draw_expanded_media(
            ctx,
            brush,
            text_ctx,
            &state.palette,
            r,
            media,
            cover,
            blurred_cover,
            alpha,
        );
        return;
    }

    if let Some(clk) = &state.expanded_clock {
        let left_x = (r.left + 26.0) as f32;
        let right_x = (r.right - 26.0) as f32;

        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::ClockBig,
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
            text_ctx,
            TextFormatId::Subtitle,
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
            text_ctx,
            TextFormatId::Badge,
            &clk.utc_offset,
            pill_rect,
            state.palette.text_primary,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Caption,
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
            text_ctx,
            TextFormatId::Title,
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
                text_ctx,
                TextFormatId::Subtitle,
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
        text_ctx,
        TextFormatId::Title,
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
            text_ctx,
            TextFormatId::Subtitle,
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
        let accent = main.accent_color.unwrap_or(state.palette.accent);
        unsafe {
            brush.SetColor(&to_color_f(state.palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track, brush);
            brush.SetColor(&to_color_f(accent, alpha));
            ctx.FillRoundedRectangle(&fill, brush);
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_expanded_media(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    media: &MediaRenderView,
    cover: Option<&CachedBitmap>,
    blurred_cover: Option<&ID2D1Bitmap1>,
    alpha: f32,
) {
    // 1. Pre-rendered horizontal directional blur ambient backdrop from album art.
    if let Some(blurred) = blurred_cover {
        draw_horizontal_blur_backdrop(ctx, blurred, r, palette.is_light, alpha);
    }

    // 2. Rounded 78x78 album cover on the left.
    let art_rect = RectF64::from_xywh(r.left + 20.0, r.top + 20.0, 78.0, 78.0);
    if let Some(bmp) = cover {
        draw_rounded_aspect_fit_bitmap(ctx, brush, bmp, art_rect, 12.0, 0.9, palette, alpha);
    } else {
        let rr = D2D1_ROUNDED_RECT {
            rect: to_rect_f(art_rect),
            radiusX: 12.0,
            radiusY: 12.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(palette.border, alpha));
            ctx.DrawRoundedRectangle(&rr, brush, 0.8, None);
        }
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Glyph,
            "\u{E8D6}",
            to_rect_f(art_rect),
            media.accent,
            alpha,
        );
    }

    // 3. Top-right 8-bar FFT spectrum visualizer.
    let spec_rect = RectF64::from_xywh(r.right - 68.0, r.top + 22.0, 44.0, 20.0);
    draw_spectrum_bars(
        ctx,
        brush,
        spec_rect,
        &media.spectrum_bars,
        media.accent,
        alpha,
    );

    // 4. Title / Artist / Synchronized Lyric + Translation.
    let text_left = (r.left + 114.0) as f32;
    let text_right = (r.right - 74.0).max(r.left + 140.0) as f32;
    let primary_line = media.lyric.as_deref().unwrap_or(&media.title);
    let secondary_line = media
        .lyric_sub
        .as_deref()
        .unwrap_or(if media.lyric.is_some() {
            &media.title
        } else {
            &media.artist
        });
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        primary_line,
        D2D_RECT_F {
            left: text_left,
            top: (r.top + 18.0) as f32,
            right: text_right,
            bottom: (r.top + 42.0) as f32,
        },
        palette.text_primary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Subtitle,
        secondary_line,
        D2D_RECT_F {
            left: text_left,
            top: (r.top + 42.0) as f32,
            right: (r.right - 22.0) as f32,
            bottom: (r.top + 64.0) as f32,
        },
        palette.text_secondary,
        alpha,
    );

    // 5. Progress bar + mm:ss timestamps.
    let bar_y = (r.top + 78.0) as f32;
    let bar_left = text_left;
    let bar_right = (r.right - 22.0) as f32;
    let track = D2D1_ROUNDED_RECT {
        rect: D2D_RECT_F {
            left: bar_left,
            top: bar_y,
            right: bar_right,
            bottom: bar_y + 4.5,
        },
        radiusX: 2.25,
        radiusY: 2.25,
    };
    let ratio = media.progress.unwrap_or(0.0).clamp(0.0, 1.0) as f32;
    let fill_w = (bar_right - bar_left).max(0.0) * ratio;
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
        ctx.FillRoundedRectangle(&track, brush);
        if fill_w > 0.5 {
            brush.SetColor(&to_color_f(media.accent, alpha));
            ctx.FillRoundedRectangle(
                &D2D1_ROUNDED_RECT {
                    rect: D2D_RECT_F {
                        right: bar_left + fill_w,
                        ..track.rect
                    },
                    ..track
                },
                brush,
            );
        }
    }
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Subtitle,
        &media.position_label,
        D2D_RECT_F {
            left: bar_left,
            top: bar_y + 6.0,
            right: bar_left + 64.0,
            bottom: bar_y + 22.0,
        },
        palette.text_muted,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Caption,
        &media.duration_label,
        D2D_RECT_F {
            left: bar_right - 64.0,
            top: bar_y + 6.0,
            right: bar_right,
            bottom: bar_y + 22.0,
        },
        palette.text_muted,
        alpha,
    );

    // 6. Interactive transport buttons + Audio Output Switcher pill.
    let layout = compute_media_controls_layout(r);
    let mut draw_ctrl_btn = |rect: RectF64, glyph: &str, highlight: bool| {
        let rr = D2D1_ROUNDED_RECT {
            rect: to_rect_f(rect),
            radiusX: 9.0,
            radiusY: 9.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(
                if highlight {
                    media.accent
                } else {
                    palette.toolbar_card_fill_active
                },
                if highlight { alpha * 0.9 } else { alpha },
            ));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha));
            ctx.DrawRoundedRectangle(&rr, brush, 0.75, None);
        }
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Glyph,
            glyph,
            to_rect_f(rect),
            palette.text_primary,
            alpha,
        );
    };
    draw_ctrl_btn(layout.prev, "\u{E892}", false);
    draw_ctrl_btn(
        layout.play_pause,
        if media.is_playing {
            "\u{E769}"
        } else {
            "\u{E768}"
        },
        true,
    );
    draw_ctrl_btn(layout.next, "\u{E893}", false);

    if layout.output_pill.width() > 38.0 {
        let rr = D2D1_ROUNDED_RECT {
            rect: to_rect_f(layout.output_pill),
            radiusX: 11.0,
            radiusY: 11.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha));
            ctx.DrawRoundedRectangle(&rr, brush, 0.75, None);
        }
        let dev_label = media.output_device_name.as_deref().unwrap_or("输出设备");
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Badge,
            dev_label,
            D2D_RECT_F {
                left: (layout.output_pill.left + 8.0) as f32,
                top: layout.output_pill.top as f32,
                right: (layout.output_pill.right - 8.0) as f32,
                bottom: layout.output_pill.bottom as f32,
            },
            palette.text_secondary,
            alpha,
        );
    }
}

fn draw_expanded_shelf(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    shelf: &ShelfRenderView,
    alpha: f32,
) {
    let layout = compute_shelf_panel_layout(r, shelf.items.len());
    let has_pages = shelf.page_count > 1;
    let title_right = if has_pages {
        layout.page_badge.left - 8.0
    } else {
        layout.clear_btn.left - 8.0
    };
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &shelf.title,
        D2D_RECT_F {
            left: (r.left + 20.0) as f32,
            top: (r.top + 12.0) as f32,
            right: title_right as f32,
            bottom: (r.top + 36.0) as f32,
        },
        palette.text_primary,
        alpha,
    );

    if has_pages {
        draw_page_badge(
            ctx,
            brush,
            text_ctx,
            palette,
            layout.page_badge,
            shelf.page_index,
            shelf.page_count,
            alpha,
        );
    }

    // Clear unpinned button
    let clear_rr = D2D1_ROUNDED_RECT {
        rect: to_rect_f(layout.clear_btn),
        radiusX: 8.0,
        radiusY: 8.0,
    };
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
        ctx.FillRoundedRectangle(&clear_rr, brush);
        brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha));
        ctx.DrawRoundedRectangle(&clear_rr, brush, 0.7, None);
    }
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Badge,
        &shelf.clear_label,
        to_rect_f(layout.clear_btn),
        palette.text_secondary,
        alpha,
    );

    if shelf.items.is_empty() {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Subtitle,
            &shelf.empty_hint,
            D2D_RECT_F {
                left: (r.left + 20.0) as f32,
                top: (r.top + 60.0) as f32,
                right: (r.right - 20.0) as f32,
                bottom: (r.bottom - 20.0) as f32,
            },
            palette.text_muted,
            alpha,
        );
        return;
    }

    for (item, row_layout) in shelf.items.iter().zip(layout.rows.iter()) {
        let rr = D2D1_ROUNDED_RECT {
            rect: to_rect_f(row_layout.row),
            radiusX: 7.0,
            radiusY: 7.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.7));
            ctx.DrawRoundedRectangle(&rr, brush, 0.6, None);
        }

        let icon = if shelf.is_files {
            if item.is_dir { "\u{E8B7}" } else { "\u{E8A5}" }
        } else if item.pinned {
            "\u{E718}"
        } else {
            "\u{E77F}"
        };
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Glyph,
            icon,
            D2D_RECT_F {
                left: (row_layout.row.left + 4.0) as f32,
                top: row_layout.row.top as f32,
                right: (row_layout.row.left + 26.0) as f32,
                bottom: row_layout.row.bottom as f32,
            },
            if item.pinned {
                palette.accent
            } else {
                palette.text_secondary
            },
            alpha,
        );

        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Subtitle,
            &item.label,
            D2D_RECT_F {
                left: (row_layout.row.left + 28.0) as f32,
                top: row_layout.row.top as f32,
                right: (row_layout.pin_btn.left - 6.0) as f32,
                bottom: row_layout.row.bottom as f32,
            },
            palette.text_primary,
            alpha,
        );

        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Glyph,
            "\u{E718}",
            to_rect_f(row_layout.pin_btn),
            if item.pinned {
                palette.accent
            } else {
                palette.text_muted
            },
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Glyph,
            "\u{E74D}",
            to_rect_f(row_layout.del_btn),
            palette.text_muted,
            alpha,
        );
    }

    if let Some(thumb) = compute_scroll_thumb(
        layout.scroll_track,
        shelf.page_index,
        shelf.page_count,
        true,
    ) {
        draw_scroll_indicator(ctx, brush, palette, layout.scroll_track, thumb, alpha);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_card_icon_button(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    rect: RectF64,
    glyph: &str,
    alpha: f32,
) {
    let rf = to_rect_f(rect);
    let rr = D2D1_ROUNDED_RECT {
        rect: rf,
        radiusX: 7.0,
        radiusY: 7.0,
    };
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.85));
        ctx.FillRoundedRectangle(&rr, brush);
        brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.75));
        ctx.DrawRoundedRectangle(&rr, brush, 0.75, None);
    }
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::GlyphSmall,
        glyph,
        rf,
        palette.text_secondary,
        alpha,
    );
}

fn draw_expanded_weather(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    w: &WeatherRenderView,
    alpha: f32,
) {
    let left_x = (r.left + 24.0) as f32;
    let right_x = (r.right - 24.0) as f32;
    let layout = compute_weather_panel_layout(r, w.enabled);

    if !w.enabled {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Title,
            &w.condition,
            D2D_RECT_F {
                left: left_x,
                top: (r.top + 22.0) as f32,
                right: right_x,
                bottom: (r.top + 48.0) as f32,
            },
            palette.text_primary,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Subtitle,
            &w.summary,
            D2D_RECT_F {
                left: left_x,
                top: (r.top + 52.0) as f32,
                right: right_x,
                bottom: (r.top + 82.0) as f32,
            },
            palette.text_secondary,
            alpha,
        );
        if let Some(btn_rect) = layout.open_settings_btn
            && !w.open_settings_label.is_empty()
        {
            let rf = to_rect_f(btn_rect);
            let rr = D2D1_ROUNDED_RECT {
                rect: rf,
                radiusX: 13.0,
                radiusY: 13.0,
            };
            unsafe {
                brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.92));
                ctx.FillRoundedRectangle(&rr, brush);
                brush.SetColor(&to_color_f(palette.accent, alpha * 0.85));
                ctx.DrawRoundedRectangle(&rr, brush, 0.9, None);
            }
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Badge,
                &w.open_settings_label,
                rf,
                palette.accent,
                alpha,
            );
        }
        return;
    }

    if let Some(ref_rect) = layout.refresh_btn {
        draw_card_icon_button(ctx, brush, text_ctx, palette, ref_rect, "\u{E72C}", alpha);
    }
    if let Some(set_rect) = layout.settings_btn {
        draw_card_icon_button(ctx, brush, text_ctx, palette, set_rect, "\u{E713}", alpha);
    }

    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::ClockBig,
        &w.temp_text,
        D2D_RECT_F {
            left: left_x,
            top: (r.top + 20.0) as f32,
            right: left_x + 120.0,
            bottom: (r.top + 72.0) as f32,
        },
        palette.text_primary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &format!("{} · {}", w.condition, w.location),
        D2D_RECT_F {
            left: left_x,
            top: (r.top + 74.0) as f32,
            right: right_x,
            bottom: (r.top + 98.0) as f32,
        },
        palette.text_secondary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Subtitle,
        &w.summary,
        D2D_RECT_F {
            left: left_x,
            top: (r.top + 100.0) as f32,
            right: right_x,
            bottom: (r.bottom - 14.0) as f32,
        },
        palette.text_muted,
        alpha,
    );

    // Precipitation mini bar chart on top-right
    for bar in compute_weather_precip_bars(r, &w.bars, w.highlight_from, w.highlight_to) {
        let rr = to_d2d_rounded_rect(bar.rounded_rect);
        let color = if bar.highlighted {
            Rgba::rgb(0x38, 0xBD, 0xF8)
        } else {
            palette.toolbar_card_fill_hover
        };
        unsafe {
            brush.SetColor(&to_color_f(color, alpha));
            ctx.FillRoundedRectangle(&rr, brush);
        }
    }
}

fn draw_expanded_power(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    p: &PowerRenderView,
    alpha: f32,
) {
    let left_x = (r.left + 26.0) as f32;
    let layout = compute_power_panel_layout(
        r,
        p.has_battery,
        !p.bluetooth_devices.is_empty(),
        p.bluetooth_page_count,
    );
    let visual = compute_power_panel_visual(r, p);
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::ClockBig,
        &visual.big_label,
        D2D_RECT_F {
            left: left_x,
            top: (r.top + 20.0) as f32,
            right: left_x + 150.0,
            bottom: (r.top + 72.0) as f32,
        },
        palette.text_primary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &p.status_line,
        to_rect_f(layout.status_line),
        palette.text_primary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Subtitle,
        &p.detail_line,
        to_rect_f(layout.detail_line),
        palette.text_secondary,
        alpha,
    );
    draw_card_icon_button(
        ctx,
        brush,
        text_ctx,
        palette,
        layout.refresh_btn,
        "\u{E72C}",
        alpha,
    );
    draw_card_icon_button(
        ctx,
        brush,
        text_ctx,
        palette,
        layout.settings_btn,
        "\u{E713}",
        alpha,
    );

    if let Some(track) = visual.battery_track {
        let track_rr = to_d2d_rounded_rect(track);
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track_rr, brush);
            if let Some(fill) = visual.battery_fill {
                let fill_rr = to_d2d_rounded_rect(fill);
                brush.SetColor(&to_color_f(visual.fill_color, alpha));
                ctx.FillRoundedRectangle(&fill_rr, brush);
            }
        }
    }

    if let Some(div) = visual.divider_rect {
        let div_rect = to_d2d_rect(div);
        unsafe {
            brush.SetColor(&to_color_f(palette.border, alpha * 0.65));
            ctx.FillRectangle(&div_rect, brush);
        }
    }

    if let Some(hdr) = visual.bt_header_rect
        && !p.bluetooth_section_title.is_empty()
    {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionLeft,
            &p.bluetooth_section_title,
            to_d2d_rect(hdr),
            palette.text_secondary,
            alpha,
        );
    }

    if let Some(badge) = layout.bt_page_badge
        && p.bluetooth_page_count > 1
    {
        let badge_rf = to_rect_f(badge);
        let badge_rr = D2D1_ROUNDED_RECT {
            rect: badge_rf,
            radiusX: 9.0,
            radiusY: 9.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.9));
            ctx.FillRoundedRectangle(&badge_rr, brush);
            brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.8));
            ctx.DrawRoundedRectangle(&badge_rr, brush, 0.75, None);
        }
        let page_text = format!("{}/{}", p.bluetooth_page_index + 1, p.bluetooth_page_count);
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Badge,
            &page_text,
            badge_rf,
            palette.text_primary,
            alpha,
        );
    } else if let Some(ovf) = visual.bt_overflow_rect
        && p.bluetooth_overflow_count > 0
    {
        let overflow_text = format!("+{}", p.bluetooth_overflow_count);
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionSmall,
            &overflow_text,
            to_d2d_rect(ovf),
            palette.text_secondary,
            alpha,
        );
    }

    for (dev, row) in p.bluetooth_devices.iter().zip(visual.bt_rows.iter()) {
        let icon_color = if dev.is_critical || dev.is_low {
            row.fill_color
        } else {
            palette.text_secondary
        };
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::GlyphSmall,
            &dev.glyph,
            to_d2d_rect(row.glyph_rect),
            icon_color,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Subtitle,
            &dev.name,
            to_d2d_rect(row.name_rect),
            palette.text_primary,
            alpha,
        );
        let track_rr = to_d2d_rounded_rect(row.bar_track);
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track_rr, brush);
            if let Some(fill) = row.bar_fill {
                let fill_rr = to_d2d_rounded_rect(fill);
                brush.SetColor(&to_color_f(row.fill_color, alpha));
                ctx.FillRoundedRectangle(&fill_rr, brush);
            }
        }
        let pct_color = if dev.is_critical || dev.is_low {
            row.fill_color
        } else {
            palette.text_secondary
        };
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionSmall,
            &row.percent_label,
            to_d2d_rect(row.percent_rect),
            pct_color,
            alpha,
        );
    }
}

fn draw_expanded_system_monitor(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    view: &SystemMonitorRenderView,
    alpha: f32,
) {
    let layout = compute_system_monitor_panel_layout(r);

    // Header row: Title + live badge
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &view.title,
        to_rect_f(layout.header_title),
        palette.text_primary,
        alpha,
    );

    if !view.status_badge.is_empty() {
        let badge_rect = to_rect_f(layout.status_badge);
        let badge_rr = D2D1_ROUNDED_RECT {
            rect: badge_rect,
            radiusX: 9.0,
            radiusY: 9.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.85));
            ctx.FillRoundedRectangle(&badge_rr, brush);
            brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.75));
            ctx.DrawRoundedRectangle(&badge_rr, brush, 0.75, None);
        }
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Badge,
            &view.status_badge,
            badge_rect,
            palette.accent,
            alpha,
        );
    }

    if !view.capsule_toggle_label.is_empty() {
        let toggle_rf = to_rect_f(layout.capsule_toggle_btn);
        let toggle_rr = D2D1_ROUNDED_RECT {
            rect: toggle_rf,
            radiusX: 10.0,
            radiusY: 10.0,
        };
        let is_pinned = view.active_capsule_metric != SystemMonitorCapsuleMetric::Off;
        let stroke = if is_pinned {
            palette.accent
        } else {
            palette.toolbar_card_stroke
        };
        let label_color = if is_pinned {
            palette.accent
        } else {
            palette.text_secondary
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.85));
            ctx.FillRoundedRectangle(&toggle_rr, brush);
            brush.SetColor(&to_color_f(stroke, alpha * 0.85));
            ctx.DrawRoundedRectangle(&toggle_rr, brush, if is_pinned { 1.0 } else { 0.75 }, None);
        }
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Badge,
            &view.capsule_toggle_label,
            toggle_rf,
            label_color,
            alpha,
        );
    }

    draw_card_icon_button(
        ctx,
        brush,
        text_ctx,
        palette,
        layout.task_manager_btn,
        "\u{E8A7}",
        alpha,
    );

    let draw_metric_card_bg = |rect: RectF64, active: bool| {
        let cr = to_rect_f(rect);
        let rr = D2D1_ROUNDED_RECT {
            rect: cr,
            radiusX: 8.0,
            radiusY: 8.0,
        };
        let stroke_color = if active {
            palette.accent
        } else {
            palette.toolbar_card_stroke
        };
        let stroke_w = if active { 1.25 } else { 0.75 };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.75));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(
                stroke_color,
                alpha * if active { 0.9 } else { 0.65 },
            ));
            ctx.DrawRoundedRectangle(&rr, brush, stroke_w, None);
        }
        cr
    };

    let draw_progress_bar = |card_rect: D2D_RECT_F, pct: f32, fill_color: Rgba| {
        let pad_x = 8.0f32;
        let bar_l = card_rect.left + pad_x;
        let bar_r = (card_rect.right - pad_x).max(bar_l + 6.0);
        let bar_b = card_rect.bottom - 7.0;
        let bar_t = bar_b - 5.0;
        let track = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: bar_l,
                top: bar_t,
                right: bar_r,
                bottom: bar_b,
            },
            radiusX: 2.5,
            radiusY: 2.5,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.border, alpha * 0.7));
            ctx.FillRoundedRectangle(&track, brush);
            let ratio = (pct / 100.0).clamp(0.0, 1.0);
            let fill_w = (bar_r - bar_l) * ratio;
            if fill_w > 1.0 {
                let fill = D2D1_ROUNDED_RECT {
                    rect: D2D_RECT_F {
                        left: bar_l,
                        top: bar_t,
                        right: bar_l + fill_w,
                        bottom: bar_b,
                    },
                    radiusX: 2.5,
                    radiusY: 2.5,
                };
                brush.SetColor(&to_color_f(fill_color, alpha));
                ctx.FillRoundedRectangle(&fill, brush);
            }
        }
    };

    // Card 1: CPU
    let cpu_cr = draw_metric_card_bg(
        layout.cpu_card,
        view.active_capsule_metric == SystemMonitorCapsuleMetric::Cpu,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionSmall,
        &view.cpu_label,
        D2D_RECT_F {
            left: cpu_cr.left + 8.0,
            top: cpu_cr.top + 4.0,
            right: cpu_cr.right - 8.0,
            bottom: cpu_cr.top + 17.0,
        },
        palette.text_muted,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::MetricValue,
        &view.cpu_value_text,
        D2D_RECT_F {
            left: cpu_cr.left + 8.0,
            top: cpu_cr.top + 18.0,
            right: cpu_cr.right - 8.0,
            bottom: cpu_cr.bottom - 14.0,
        },
        palette.text_primary,
        alpha,
    );
    draw_progress_bar(cpu_cr, view.cpu_percent, palette.accent);

    // Card 2: Memory
    let mem_cr = draw_metric_card_bg(
        layout.memory_card,
        view.active_capsule_metric == SystemMonitorCapsuleMetric::Memory,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionSmall,
        &view.memory_label,
        D2D_RECT_F {
            left: mem_cr.left + 8.0,
            top: mem_cr.top + 4.0,
            right: mem_cr.right - 8.0,
            bottom: mem_cr.top + 17.0,
        },
        palette.text_muted,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::MetricValue,
        &view.memory_value_text,
        D2D_RECT_F {
            left: mem_cr.left + 8.0,
            top: mem_cr.top + 16.0,
            right: mem_cr.right - 8.0,
            bottom: mem_cr.top + 33.0,
        },
        palette.text_primary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionSmall,
        &view.memory_detail_text,
        D2D_RECT_F {
            left: mem_cr.left + 8.0,
            top: mem_cr.top + 31.0,
            right: mem_cr.right - 8.0,
            bottom: mem_cr.bottom - 12.0,
        },
        palette.text_secondary,
        alpha,
    );
    let mem_color = if palette.is_light {
        Rgba::rgb(0x25, 0x63, 0xEB)
    } else {
        Rgba::rgb(0x34, 0xC7, 0x59)
    };
    draw_progress_bar(mem_cr, view.memory_percent, mem_color);

    // Card 3: Network RX/TX
    let net_cr = draw_metric_card_bg(
        layout.network_card,
        view.active_capsule_metric == SystemMonitorCapsuleMetric::Network,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionSmall,
        &view.network_label,
        D2D_RECT_F {
            left: net_cr.left + 8.0,
            top: net_cr.top + 4.0,
            right: net_cr.right - 8.0,
            bottom: net_cr.top + 17.0,
        },
        palette.text_muted,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionLeft,
        &view.net_down_text,
        D2D_RECT_F {
            left: net_cr.left + 8.0,
            top: net_cr.top + 18.0,
            right: net_cr.right - 8.0,
            bottom: net_cr.top + 34.0,
        },
        palette.text_primary,
        alpha,
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionLeft,
        &view.net_up_text,
        D2D_RECT_F {
            left: net_cr.left + 8.0,
            top: net_cr.top + 34.0,
            right: net_cr.right - 8.0,
            bottom: net_cr.bottom - 4.0,
        },
        palette.text_secondary,
        alpha,
    );

    // Bottom section: 30s Trend sparkline (CPU + Memory)
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::CaptionSmall,
        &view.trend_label,
        to_rect_f(layout.trend_label),
        palette.text_muted,
        alpha,
    );

    let chart_rect = to_rect_f(layout.trend_chart);
    let chart_rr = D2D1_ROUNDED_RECT {
        rect: chart_rect,
        radiusX: 7.0,
        radiusY: 7.0,
    };
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.55));
        ctx.FillRoundedRectangle(&chart_rr, brush);
        brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.55));
        ctx.DrawRoundedRectangle(&chart_rr, brush, 0.75, None);

        // Subtle mid-grid line (50%)
        let mid_y = (chart_rect.top + chart_rect.bottom) * 0.5;
        brush.SetColor(&to_color_f(palette.border, alpha * 0.45));
        ctx.DrawLine(
            Vector2 {
                X: chart_rect.left + 4.0,
                Y: mid_y,
            },
            Vector2 {
                X: chart_rect.right - 4.0,
                Y: mid_y,
            },
            brush,
            0.75,
            None,
        );

        let mem_pts =
            compute_trend_polyline_points(layout.trend_chart, &view.memory_history, 100.0);
        if mem_pts.len() >= 2 {
            brush.SetColor(&to_color_f(mem_color, alpha * 0.75));
            for pair in mem_pts.windows(2) {
                ctx.DrawLine(
                    Vector2 {
                        X: pair[0].0,
                        Y: pair[0].1,
                    },
                    Vector2 {
                        X: pair[1].0,
                        Y: pair[1].1,
                    },
                    brush,
                    1.3,
                    None,
                );
            }
        }

        let cpu_pts = compute_trend_polyline_points(layout.trend_chart, &view.cpu_history, 100.0);
        if cpu_pts.len() >= 2 {
            brush.SetColor(&to_color_f(palette.accent, alpha));
            for pair in cpu_pts.windows(2) {
                ctx.DrawLine(
                    Vector2 {
                        X: pair[0].0,
                        Y: pair[0].1,
                    },
                    Vector2 {
                        X: pair[1].0,
                        Y: pair[1].1,
                    },
                    brush,
                    1.7,
                    None,
                );
            }
        }
    }
}

fn draw_expanded_agy(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    agy: &crate::AgyRenderView,
    alpha: f32,
) {
    let layout = crate::compute_agy_panel_layout(
        r,
        agy.metrics.len(),
        !agy.status_pill.is_empty(),
        !agy.context_meta_right.is_empty(),
        agy.context_legend.len(),
    );

    // Header row: Title + model badge + state-aware status pill (Running / Waiting / Idle)
    if !agy.status_pill.is_empty() {
        let pill_rect = D2D_RECT_F {
            left: layout.status_pill.left as f32,
            top: layout.status_pill.top as f32,
            right: layout.status_pill.right as f32,
            bottom: layout.status_pill.bottom as f32,
        };
        let pill_rr = D2D1_ROUNDED_RECT {
            rect: pill_rect,
            radiusX: 10.0,
            radiusY: 10.0,
        };
        let pill_style = compute_agy_status_pill_style(agy.agent_state, palette);
        unsafe {
            brush.SetColor(&to_color_f(pill_style.fill, alpha));
            ctx.FillRoundedRectangle(&pill_rr, brush);
            brush.SetColor(&to_color_f(pill_style.stroke, alpha));
            ctx.DrawRoundedRectangle(&pill_rr, brush, 0.75, None);
        }
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Badge,
            &agy.status_pill,
            pill_rect,
            pill_style.text,
            alpha,
        );
    }

    draw_card_icon_button(
        ctx,
        brush,
        text_ctx,
        palette,
        layout.refresh_btn,
        "\u{E72C}",
        alpha,
    );
    draw_card_icon_button(
        ctx,
        brush,
        text_ctx,
        palette,
        layout.settings_btn,
        "\u{E713}",
        alpha,
    );

    let header_text = format_agy_header_text(&agy.title, &agy.model_badge);
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &header_text,
        D2D_RECT_F {
            left: layout.header_title.left as f32,
            top: layout.header_title.top as f32,
            right: layout.header_title.right as f32,
            bottom: layout.header_title.bottom as f32,
        },
        palette.text_primary,
        alpha,
    );

    if !agy.has_data {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Subtitle,
            &agy.empty_hint,
            D2D_RECT_F {
                left: (r.left + 18.0) as f32,
                top: (r.top + 54.0) as f32,
                right: (r.right - 18.0) as f32,
                bottom: (r.bottom - 18.0) as f32,
            },
            palette.text_muted,
            alpha,
        );
        return;
    }

    // Middle Section: 3 pure-local telemetry cards (Session, Cache Hit, Output)
    for (card_rect, metric) in layout.metric_cards.iter().zip(agy.metrics.iter()) {
        let cr = D2D_RECT_F {
            left: card_rect.left as f32,
            top: card_rect.top as f32,
            right: card_rect.right as f32,
            bottom: card_rect.bottom as f32,
        };
        let rr = D2D1_ROUNDED_RECT {
            rect: cr,
            radiusX: 8.0,
            radiusY: 8.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.72));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.65));
            ctx.DrawRoundedRectangle(&rr, brush, 0.75, None);
        }
        let pad_x = 8.0f32;
        let inner_l = cr.left + pad_x;
        let inner_r = (cr.right - pad_x).max(inner_l + 8.0);
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionSmall,
            &metric.label,
            D2D_RECT_F {
                left: inner_l,
                top: cr.top + 2.0,
                right: inner_r,
                bottom: cr.top + 15.0,
            },
            palette.text_muted,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::MetricValue,
            &metric.value,
            D2D_RECT_F {
                left: inner_l,
                top: cr.top + 15.0,
                right: inner_r,
                bottom: cr.top + 31.0,
            },
            metric.accent.unwrap_or(palette.text_primary),
            alpha,
        );
        if !metric.detail.is_empty() {
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::CaptionSmall,
                &metric.detail,
                D2D_RECT_F {
                    left: inner_l,
                    top: cr.top + 31.0,
                    right: inner_r,
                    bottom: cr.bottom - 2.0,
                },
                palette.text_secondary,
                alpha,
            );
        }
    }

    // Secondary Strip: Persisted Checklist progress and/or optional Quota summary or Activity recency
    let strip_layout = compute_agy_secondary_strip_layout(
        layout.secondary_strip,
        agy.checklist.as_ref(),
        !agy.quota_summary.is_empty(),
        !agy.activity_summary.is_empty(),
        palette,
    );

    if let (Some(cl), Some(cl_layout)) = (&agy.checklist, strip_layout.checklist) {
        let bar_rr = to_d2d_rounded_rect(cl_layout.bar_track);
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&bar_rr, brush);
            if let Some(fill) = cl_layout.bar_fill {
                let fill_rr = to_d2d_rounded_rect(fill);
                brush.SetColor(&to_color_f(cl_layout.fill_color, alpha));
                ctx.FillRoundedRectangle(&fill_rr, brush);
            }
        }
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionSmall,
            &cl.label,
            to_d2d_rect(cl_layout.label_rect),
            cl_layout.label_color,
            alpha,
        );
    }

    if let Some(quota_rect) = strip_layout.quota_rect {
        draw_text(
            ctx,
            brush,
            text_ctx,
            if strip_layout.quota_uses_right_aligned_caption {
                TextFormatId::Caption
            } else {
                TextFormatId::CaptionSmall
            },
            &agy.quota_summary,
            to_d2d_rect(quota_rect),
            palette.text_muted,
            alpha,
        );
    } else if let Some(activity_rect) = strip_layout.activity_rect {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionSmall,
            &agy.activity_summary,
            to_d2d_rect(activity_rect),
            palette.text_muted,
            alpha,
        );
    }

    // Bottom Context Window occupancy + burn rate / ETA / compaction + segmented bar + legend
    if !agy.context_label.is_empty() {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionLeft,
            &agy.context_label,
            D2D_RECT_F {
                left: layout.context_label_left.left as f32,
                top: layout.context_label_left.top as f32,
                right: layout.context_label_left.right as f32,
                bottom: layout.context_label_left.bottom as f32,
            },
            palette.text_secondary,
            alpha,
        );
    }
    if !agy.context_meta_right.is_empty() {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Caption,
            &agy.context_meta_right,
            D2D_RECT_F {
                left: layout.context_meta_right.left as f32,
                top: layout.context_meta_right.top as f32,
                right: layout.context_meta_right.right as f32,
                bottom: layout.context_meta_right.bottom as f32,
            },
            palette.text_muted,
            alpha,
        );
    }

    if let Some(frac) = agy.context_fraction {
        let bar_layout = compute_agy_context_bar_layout(
            layout.context_bar,
            frac,
            agy.context_tone_color,
            &agy.context_slices,
        );
        let track_rr = to_d2d_rounded_rect(bar_layout.track);
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&track_rr, brush);
        }
        for seg in bar_layout.segments {
            let seg_rr = to_d2d_rounded_rect(seg.rounded_rect);
            unsafe {
                brush.SetColor(&to_color_f(seg.color, alpha));
                ctx.FillRoundedRectangle(&seg_rr, brush);
            }
        }
    }

    // Category breakdown legend (top 3-4 categories with colored dots matching the segmented bar)
    for (item_rect, item) in layout.legend_items.iter().zip(agy.context_legend.iter()) {
        let dot_r = 3.0f32;
        let dot_cx = item_rect.left as f32 + dot_r;
        let dot_cy = item_rect.center_y() as f32;
        unsafe {
            brush.SetColor(&to_color_f(item.color, alpha));
            ctx.FillEllipse(
                &D2D1_ELLIPSE {
                    point: Vector2 {
                        X: dot_cx,
                        Y: dot_cy,
                    },
                    radiusX: dot_r,
                    radiusY: dot_r,
                },
                brush,
            );
        }
        let text = format!("{} {}", item.label, item.value);
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionSmall,
            &text,
            D2D_RECT_F {
                left: dot_cx + dot_r + 4.0,
                top: item_rect.top as f32,
                right: item_rect.right as f32,
                bottom: item_rect.bottom as f32,
            },
            palette.text_secondary,
            alpha,
        );
    }
}

fn draw_toolbar(
    factory: &ID2D1Factory1,
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    squircle_cache: &mut BoundedGeometryCache<ID2D1PathGeometry>,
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
    let toolbar_xf = if applied_scale {
        let center = Vector2 {
            X: tb.shell_rect.center_x() as f32,
            Y: tb.shell_rect.center_y() as f32,
        };
        let scaled = Matrix3x2::scale_around(scale, scale, center) * prev_transform;
        unsafe { ctx.SetTransform(&scaled) };
        scaled
    } else {
        prev_transform
    };

    let res = (|| -> Result<(), RenderError> {
        let shadow_rect = RectF64::from_xywh(
            tb.shell_rect.left - 1.0,
            tb.shell_rect.top + 1.0,
            tb.shell_rect.width() + 2.0,
            tb.shell_rect.height() + 2.0,
        );
        let shadow_geom = get_cached_squircle(
            factory,
            squircle_cache,
            shadow_rect,
            TOOLBAR_SHELL_RADIUS + 1.0,
        )?;
        let shell_geom =
            get_cached_squircle(factory, squircle_cache, tb.shell_rect, TOOLBAR_SHELL_RADIUS)?;
        unsafe {
            let shadow_xf = Matrix3x2::translation(shadow_rect.left as f32, shadow_rect.top as f32)
                * toolbar_xf;
            ctx.SetTransform(&shadow_xf);
            brush.SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 60), alpha));
            ctx.FillGeometry(&shadow_geom, brush, None);

            let shell_xf =
                Matrix3x2::translation(tb.shell_rect.left as f32, tb.shell_rect.top as f32)
                    * toolbar_xf;
            ctx.SetTransform(&shell_xf);
            brush.SetColor(&to_color_f(palette.surface, alpha));
            ctx.FillGeometry(&shell_geom, brush, None);
            brush.SetColor(&to_color_f(palette.border, alpha));
            ctx.DrawGeometry(&shell_geom, brush, 0.5, None);
            ctx.SetTransform(&toolbar_xf);
        }

        for btn in &tb.buttons {
            let mut btn_xf = Matrix3x2::identity();
            let lift = btn.hovered && !btn.disabled;
            if lift {
                unsafe { ctx.GetTransform(&mut btn_xf) };
                let c = Vector2 {
                    X: btn.rect.center_x() as f32,
                    Y: btn.rect.center_y() as f32,
                };
                let lifted = Matrix3x2::scale_around(1.07, 1.07, c)
                    * Matrix3x2::translation(0.0, -1.5)
                    * btn_xf;
                unsafe { ctx.SetTransform(&lifted) };
            }

            let rr = D2D1_ROUNDED_RECT {
                rect: to_rect_f(btn.rect),
                radiusX: TOOLBAR_BUTTON_RADIUS as f32,
                radiusY: TOOLBAR_BUTTON_RADIUS as f32,
            };
            let fill = if btn.active {
                palette.toolbar_card_fill_active
            } else if lift {
                palette.toolbar_card_fill_hover
            } else {
                palette.toolbar_card_fill
            };
            let stroke = if btn.active {
                palette.accent
            } else if lift {
                palette.toolbar_card_stroke_active
            } else {
                palette.toolbar_card_stroke
            };
            let glyph_color = if btn.disabled {
                palette.toolbar_glyph_disabled
            } else if btn.active {
                palette.toolbar_glyph_active
            } else if lift {
                palette.text_primary
            } else {
                palette.toolbar_glyph_idle
            };

            unsafe {
                brush.SetColor(&to_color_f(fill, alpha));
                ctx.FillRoundedRectangle(&rr, brush);
                brush.SetColor(&to_color_f(
                    stroke,
                    if btn.active { alpha * 0.85 } else { alpha },
                ));
                ctx.DrawRoundedRectangle(&rr, brush, if btn.active { 1.3 } else { 1.0 }, None);
            }
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::ToolbarGlyph,
                &btn.glyph,
                to_rect_f(btn.rect),
                glyph_color,
                alpha,
            );
            if btn.active {
                let dot = D2D1_ELLIPSE {
                    point: Vector2 {
                        X: btn.rect.center_x() as f32,
                        Y: (btn.rect.bottom - 3.5) as f32,
                    },
                    radiusX: 2.0,
                    radiusY: 2.0,
                };
                unsafe {
                    brush.SetColor(&to_color_f(palette.accent, alpha));
                    ctx.FillEllipse(&dot, brush);
                }
            }
            if lift {
                unsafe { ctx.SetTransform(&btn_xf) };
            }
        }

        if let Some(hovered_btn) = tb
            .buttons
            .iter()
            .find(|b| b.hovered && !b.disabled && !b.label.is_empty())
        {
            let label_w = measure_text(text_ctx, TextFormatId::Badge, &hovered_btn.label);
            let tip_rect = compute_toolbar_tooltip_rect(tb.shell_rect, hovered_btn.rect, label_w);
            let tip_rf = to_rect_f(tip_rect);
            let shadow_rr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: tip_rf.left,
                    top: tip_rf.top + 1.5,
                    right: tip_rf.right,
                    bottom: tip_rf.bottom + 1.5,
                },
                radiusX: 11.0,
                radiusY: 11.0,
            };
            let tip_rr = D2D1_ROUNDED_RECT {
                rect: tip_rf,
                radiusX: 11.0,
                radiusY: 11.0,
            };
            unsafe {
                brush.SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 60), alpha));
                ctx.FillRoundedRectangle(&shadow_rr, brush);
                brush.SetColor(&to_color_f(palette.surface, alpha));
                ctx.FillRoundedRectangle(&tip_rr, brush);
                brush.SetColor(&to_color_f(palette.border, alpha));
                ctx.DrawRoundedRectangle(&tip_rr, brush, 0.75, None);
            }
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Badge,
                &hovered_btn.label,
                tip_rf,
                palette.text_primary,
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

#[allow(clippy::too_many_arguments)]
fn draw_expanded_screenshot_gallery(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    r: RectF64,
    gallery: &ScreenshotGalleryView,
    gallery_thumbs: &HashMap<u64, CachedBitmap>,
    alpha: f32,
) {
    let layout = compute_screenshot_gallery_layout(r, gallery.items.len());
    let has_pages = gallery.page_count > 1;
    let title_right = if has_pages {
        layout.page_badge.left - 8.0
    } else {
        layout.clear_btn.left - 8.0
    };
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Title,
        &gallery.title,
        D2D_RECT_F {
            left: (r.left + 20.0) as f32,
            top: (r.top + 11.0) as f32,
            right: title_right as f32,
            bottom: (r.top + 36.0) as f32,
        },
        palette.text_primary,
        alpha,
    );

    if has_pages {
        draw_page_badge(
            ctx,
            brush,
            text_ctx,
            palette,
            layout.page_badge,
            gallery.page_index,
            gallery.page_count,
            alpha,
        );
    }

    // Clear unpinned button
    let clear_rr = D2D1_ROUNDED_RECT {
        rect: to_rect_f(layout.clear_btn),
        radiusX: 8.0,
        radiusY: 8.0,
    };
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
        ctx.FillRoundedRectangle(&clear_rr, brush);
        brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha));
        ctx.DrawRoundedRectangle(&clear_rr, brush, 0.7, None);
    }
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Badge,
        &gallery.clear_label,
        to_rect_f(layout.clear_btn),
        palette.text_secondary,
        alpha,
    );

    if gallery.items.is_empty() {
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::Subtitle,
            &gallery.empty_hint,
            D2D_RECT_F {
                left: (r.left + 20.0) as f32,
                top: (r.top + 60.0) as f32,
                right: (r.right - 20.0) as f32,
                bottom: (r.bottom - 18.0) as f32,
            },
            palette.text_muted,
            alpha,
        );
        return;
    }

    for (item, card_layout) in gallery.items.iter().zip(layout.cards.iter()) {
        let rr = D2D1_ROUNDED_RECT {
            rect: to_rect_f(card_layout.card),
            radiusX: 10.0,
            radiusY: 10.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha));
            ctx.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(
                if item.pinned {
                    palette.accent
                } else {
                    palette.toolbar_card_stroke
                },
                alpha * 0.8,
            ));
            ctx.DrawRoundedRectangle(&rr, brush, if item.pinned { 1.0 } else { 0.65 }, None);
        }

        let bmp = item
            .thumb
            .as_ref()
            .and_then(|t| gallery_thumbs.get(&t.revision));
        if let Some(bmp) = bmp {
            draw_rounded_aspect_fit_bitmap(
                ctx,
                brush,
                bmp,
                card_layout.thumb,
                6.0,
                0.7,
                palette,
                alpha,
            );
        } else {
            let ph_rr = D2D1_ROUNDED_RECT {
                rect: to_rect_f(card_layout.thumb),
                radiusX: 6.0,
                radiusY: 6.0,
            };
            unsafe {
                brush.SetColor(&to_color_f(palette.toolbar_card_fill, alpha));
                ctx.FillRoundedRectangle(&ph_rr, brush);
            }
            draw_text(
                ctx,
                brush,
                text_ctx,
                TextFormatId::Glyph,
                "\u{EB9F}",
                to_rect_f(card_layout.thumb),
                palette.text_muted,
                alpha,
            );
        }

        // Dimensions footer + pin/delete mini icons (rendered with Segoe MDL2 Assets font!)
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::CaptionLeft,
            &item.size_label,
            D2D_RECT_F {
                left: (card_layout.card.left + 6.0) as f32,
                top: (card_layout.card.bottom - 20.0) as f32,
                right: (card_layout.pin_btn.left - 2.0) as f32,
                bottom: (card_layout.card.bottom - 2.0) as f32,
            },
            palette.text_secondary,
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::GlyphSmall,
            "\u{E718}",
            to_rect_f(card_layout.pin_btn),
            if item.pinned {
                palette.accent
            } else {
                palette.text_muted
            },
            alpha,
        );
        draw_text(
            ctx,
            brush,
            text_ctx,
            TextFormatId::GlyphSmall,
            "\u{E74D}",
            to_rect_f(card_layout.del_btn),
            palette.text_muted,
            alpha,
        );
    }

    if let Some(thumb) = compute_scroll_thumb(
        layout.scroll_track,
        gallery.page_index,
        gallery.page_count,
        false,
    ) {
        draw_scroll_indicator(ctx, brush, palette, layout.scroll_track, thumb, alpha);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_page_badge(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    palette: &ThemePalette,
    rect: RectF64,
    page_index: usize,
    page_count: usize,
    alpha: f32,
) {
    let badge_rr = D2D1_ROUNDED_RECT {
        rect: to_rect_f(rect),
        radiusX: 8.0,
        radiusY: 8.0,
    };
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill, alpha));
        ctx.FillRoundedRectangle(&badge_rr, brush);
        brush.SetColor(&to_color_f(palette.toolbar_card_stroke, alpha * 0.7));
        ctx.DrawRoundedRectangle(&badge_rr, brush, 0.65, None);
    }
    let page_label = format!(
        "{}/{}",
        page_index.min(page_count.saturating_sub(1)) + 1,
        page_count
    );
    draw_text(
        ctx,
        brush,
        text_ctx,
        TextFormatId::Badge,
        &page_label,
        to_rect_f(rect),
        palette.text_secondary,
        alpha,
    );
}

fn draw_scroll_indicator(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    palette: &ThemePalette,
    track: RectF64,
    thumb: RectF64,
    alpha: f32,
) {
    let track_rr = D2D1_ROUNDED_RECT {
        rect: to_rect_f(track),
        radiusX: 1.5,
        radiusY: 1.5,
    };
    let thumb_rr = D2D1_ROUNDED_RECT {
        rect: to_rect_f(thumb),
        radiusX: 1.5,
        radiusY: 1.5,
    };
    unsafe {
        brush.SetColor(&to_color_f(palette.toolbar_card_fill_active, alpha * 0.8));
        ctx.FillRoundedRectangle(&track_rr, brush);
        brush.SetColor(&to_color_f(palette.text_muted, alpha));
        ctx.FillRoundedRectangle(&thumb_rr, brush);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_text(
    ctx: &ID2D1DeviceContext,
    brush: &ID2D1SolidColorBrush,
    text_ctx: &mut TextDrawContext<'_>,
    format_id: TextFormatId,
    text: &str,
    rect: D2D_RECT_F,
    color: Rgba,
    alpha_mul: f32,
) {
    if text.is_empty() {
        return;
    }
    let max_w = rect.right - rect.left;
    let max_h = rect.bottom - rect.top;
    if !max_w.is_finite() || !max_h.is_finite() || max_w <= 0.0 || max_h <= 0.0 {
        return;
    }
    let dwrite = text_ctx.dwrite;
    let format = text_ctx.formats.get(format_id);
    let scratch = &mut *text_ctx.utf16_scratch;
    let origin = Vector2 {
        X: rect.left,
        Y: rect.top,
    };
    let _ = text_ctx.cache.with_or_try_insert(
        format_id,
        max_w,
        max_h,
        text,
        |w, h| create_cached_text_layout(dwrite, format, scratch, text, w, h),
        |cached| unsafe {
            brush.SetColor(&to_color_f(color, alpha_mul));
            ctx.DrawTextLayout(origin, &cached.layout, brush, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        },
    );
}
