//! Direct3D 11 + Direct2D 1.1 + DirectWrite + DirectComposition renderer for DLAND.
//!
//! No Skia or software rasterizer bloat: relies exclusively on Windows inbox
//! graphics DLLs (`d3d11.dll`, `d2d1.dll`, `dwrite.dll`, `dcomp.dll`, `dxgi.dll`).

use dland_core::activity::ActivitySet;
use dland_core::agy::AgyAgentState;
use dland_core::annotation::Rgba;
use dland_core::config::SystemMonitorCapsuleMetric;
use dland_core::rolling_clock::RollingChar;
use dland_core::squircle::RectF64;
use thiserror::Error;

#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) mod backend_rules;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) mod cache;
#[cfg(windows)]
pub mod d2d_draw;
#[cfg(windows)]
pub mod dcomp_backend;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) mod draw_layout;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) mod fly_in_math;
#[cfg(windows)]
pub mod fly_in_overlay;

#[derive(Debug, Error)]
pub enum RenderError {
    #[error("graphics API error: {0}")]
    Api(String),
    #[error("graphics device lost: {0}")]
    DeviceLost(String),
}

/// Adaptive dark/light surface palette matching Shima's high-contrast island aesthetic.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ThemePalette {
    pub is_light: bool,
    pub surface: Rgba,
    pub border: Rgba,
    pub text_primary: Rgba,
    pub text_secondary: Rgba,
    pub text_muted: Rgba,
    pub accent: Rgba,
    pub toolbar_card_fill: Rgba,
    pub toolbar_card_fill_hover: Rgba,
    pub toolbar_card_fill_active: Rgba,
    pub toolbar_card_stroke: Rgba,
    pub toolbar_card_stroke_active: Rgba,
    pub toolbar_glyph_idle: Rgba,
    pub toolbar_glyph_active: Rgba,
    pub toolbar_glyph_disabled: Rgba,
}

impl ThemePalette {
    pub const DARK: Self = Self {
        is_light: false,
        surface: Rgba::rgba(0x00, 0x00, 0x00, 0xFA),
        border: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x29),
        text_primary: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xED),
        text_secondary: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xA6),
        text_muted: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x73),
        accent: Rgba::rgb(0x10, 0xAE, 0xFF),
        toolbar_card_fill: Rgba::rgba(0x1C, 0x1C, 0x1E, 0x0D),
        toolbar_card_fill_hover: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x24),
        toolbar_card_fill_active: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x1F),
        toolbar_card_stroke: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x29),
        toolbar_card_stroke_active: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x66),
        toolbar_glyph_idle: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xB8),
        toolbar_glyph_active: Rgba::rgba(0xFF, 0xFF, 0xFF, 0xF2),
        toolbar_glyph_disabled: Rgba::rgba(0xFF, 0xFF, 0xFF, 0x3D),
    };

    pub const LIGHT: Self = Self {
        is_light: true,
        surface: Rgba::rgba(0xF6, 0xF5, 0xF0, 0xF8),
        border: Rgba::rgba(0x14, 0x14, 0x13, 0x1F),
        text_primary: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xEB),
        text_secondary: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xA6),
        text_muted: Rgba::rgba(0x1D, 0x1D, 0x1F, 0x73),
        accent: Rgba::rgb(0x07, 0xC1, 0x60),
        toolbar_card_fill: Rgba::rgba(0x00, 0x00, 0x00, 0x0A),
        toolbar_card_fill_hover: Rgba::rgba(0x00, 0x00, 0x00, 0x1F),
        toolbar_card_fill_active: Rgba::rgba(0x00, 0x00, 0x00, 0x18),
        toolbar_card_stroke: Rgba::rgba(0x00, 0x00, 0x00, 0x1F),
        toolbar_card_stroke_active: Rgba::rgba(0x00, 0x00, 0x00, 0x4D),
        toolbar_glyph_idle: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xB3),
        toolbar_glyph_active: Rgba::rgba(0x1D, 0x1D, 0x1F, 0xF5),
        toolbar_glyph_disabled: Rgba::rgba(0x1D, 0x1D, 0x1F, 0x47),
    };
}

#[derive(Debug, Clone)]
pub struct ToolbarButtonState {
    pub rect: RectF64,
    pub glyph: String,
    pub label: String,
    pub hovered: bool,
    pub active: bool,
    pub disabled: bool,
}

#[derive(Debug, Clone)]
pub struct ToolbarRenderState {
    pub shell_rect: RectF64,
    pub buttons: Vec<ToolbarButtonState>,
    pub scale: f64,
    pub opacity: f64,
}

#[derive(Debug, Clone)]
pub struct ExpandedClockView {
    pub time_hms: String,
    pub date_text: String,
    pub utc_offset: String,
    pub zone_name: String,
}

/// CPU BGRA8 thumbnail image cached on GPU per `revision` (used by screenshot capsule & media art).
#[derive(Debug, Clone)]
pub struct ThumbnailPreview {
    pub revision: u64,
    pub width: u32,
    pub height: u32,
    pub bgra: std::sync::Arc<[u8]>,
}

/// Active microphone (orange) and webcam (green) privacy dots rendered inside the island.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct PrivacyDotsView {
    pub mic_active: bool,
    pub cam_active: bool,
}

impl PrivacyDotsView {
    pub fn any(self) -> bool {
        self.mic_active || self.cam_active
    }

    pub fn count(self) -> usize {
        usize::from(self.mic_active) + usize::from(self.cam_active)
    }
}

/// Rich media playback state rendered in both Pill (cover + 8-bar spectrum) and Expanded modes.
#[derive(Debug, Clone)]
pub struct MediaRenderView {
    pub title: String,
    pub artist: String,
    pub lyric: Option<String>,
    pub lyric_sub: Option<String>,
    pub is_playing: bool,
    pub progress: Option<f64>,
    pub position_label: String,
    pub duration_label: String,
    pub accent: Rgba,
    pub spectrum_bars: [f32; 8],
    pub output_device_name: Option<String>,
    pub cover: Option<ThumbnailPreview>,
}

#[derive(Debug, Clone)]
pub struct ShelfRenderItem {
    pub id: u64,
    pub label: String,
    pub meta: String,
    pub pinned: bool,
    pub is_dir: bool,
}

#[derive(Debug, Clone)]
pub struct ShelfRenderView {
    pub is_files: bool,
    pub title: String,
    pub empty_hint: String,
    pub clear_label: String,
    pub page_index: usize,
    pub page_count: usize,
    pub items: Vec<ShelfRenderItem>,
}

#[derive(Debug, Clone)]
pub struct WeatherRenderView {
    pub temp_text: String,
    pub condition: String,
    pub location: String,
    pub summary: String,
    pub open_settings_label: String,
    pub bars: Vec<f64>,
    pub highlight_from: i32,
    pub highlight_to: i32,
    pub enabled: bool,
}

/// Shared pure-Rust layout geometry for the expanded Weather panel.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct WeatherPanelLayout {
    pub refresh_btn: Option<RectF64>,
    pub settings_btn: Option<RectF64>,
    pub precip_chart: Option<RectF64>,
    pub open_settings_btn: Option<RectF64>,
}

/// Computes non-overlapping interactive and chart rects for the expanded Weather panel.
pub fn compute_weather_panel_layout(body: RectF64, enabled: bool) -> WeatherPanelLayout {
    let left_x = body.left + 24.0;
    let right_x = body.right - 24.0;
    let inner_w = (right_x - left_x).max(80.0);

    if !enabled {
        let btn_w = 138.0_f64.min(inner_w);
        let open_settings_btn = RectF64::from_xywh(left_x, body.top + 92.0, btn_w, 26.0);
        return WeatherPanelLayout {
            refresh_btn: None,
            settings_btn: None,
            precip_chart: None,
            open_settings_btn: Some(open_settings_btn),
        };
    }

    let btn_size = 24.0;
    let btn_gap = 6.0;
    let btn_top = body.top + 16.0;
    let settings_btn = RectF64::from_xywh(right_x - btn_size, btn_top, btn_size, btn_size);
    let refresh_btn = RectF64::from_xywh(
        settings_btn.left - btn_gap - btn_size,
        btn_top,
        btn_size,
        btn_size,
    );

    let chart_left = left_x + 132.0;
    let chart_right = (refresh_btn.left - 10.0).max(chart_left + 40.0);
    let precip_chart = RectF64::from_xywh(
        chart_left,
        body.top + 28.0,
        (chart_right - chart_left).max(0.0),
        38.0,
    );

    WeatherPanelLayout {
        refresh_btn: Some(refresh_btn),
        settings_btn: Some(settings_btn),
        precip_chart: Some(precip_chart),
        open_settings_btn: None,
    }
}

/// Shared pure-Rust layout geometry for the expanded Power & Bluetooth panel.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PowerPanelLayout {
    pub status_line: RectF64,
    pub detail_line: RectF64,
    pub refresh_btn: RectF64,
    pub settings_btn: RectF64,
    pub divider_rect: Option<RectF64>,
    pub bt_header_rect: Option<RectF64>,
    pub bt_page_badge: Option<RectF64>,
}

/// Computes non-overlapping header buttons, text bounds, and Bluetooth pagination badge
/// for the expanded Power panel.
pub fn compute_power_panel_layout(
    body: RectF64,
    has_battery: bool,
    has_bluetooth: bool,
    bt_page_count: usize,
) -> PowerPanelLayout {
    let left_x = body.left + 26.0;
    let right_x = body.right - 26.0;
    let btn_size = 24.0;
    let btn_gap = 6.0;
    let btn_top = body.top + 20.0;

    let settings_btn = RectF64::from_xywh(right_x - btn_size, btn_top, btn_size, btn_size);
    let refresh_btn = RectF64::from_xywh(
        settings_btn.left - btn_gap - btn_size,
        btn_top,
        btn_size,
        btn_size,
    );

    let text_left = left_x + 152.0;
    let status_right = (refresh_btn.left - 8.0).max(text_left);
    let status_line =
        RectF64::from_xywh(text_left, body.top + 26.0, status_right - text_left, 26.0);
    let detail_line = RectF64::from_xywh(
        text_left,
        body.top + 54.0,
        (right_x - text_left).max(0.0),
        24.0,
    );

    if !has_bluetooth {
        return PowerPanelLayout {
            status_line,
            detail_line,
            refresh_btn,
            settings_btn,
            divider_rect: None,
            bt_header_rect: None,
            bt_page_badge: None,
        };
    }

    let divider_y = if has_battery {
        body.top + 100.0
    } else {
        body.top + 82.0
    };
    let divider_rect = Some(RectF64::from_xywh(
        left_x,
        divider_y,
        (right_x - left_x).max(0.0),
        1.0,
    ));

    let header_top = divider_y + 4.0;
    let header_h = 18.0;
    let bt_page_badge = (bt_page_count > 1).then(|| {
        let badge_w = 48.0_f64.min((right_x - left_x).max(0.0));
        RectF64::from_xywh(right_x - badge_w, header_top, badge_w, header_h)
    });
    let bt_header_right = bt_page_badge
        .map(|b| (b.left - 6.0).max(left_x))
        .unwrap_or(right_x);
    let bt_header_rect = Some(RectF64::from_xywh(
        left_x,
        header_top,
        (bt_header_right - left_x).max(0.0),
        header_h,
    ));

    PowerPanelLayout {
        status_line,
        detail_line,
        refresh_btn,
        settings_btn,
        divider_rect,
        bt_header_rect,
        bt_page_badge,
    }
}

/// Maximum number of Bluetooth battery device rows shown inside the expanded Power panel.
pub const POWER_BLUETOOTH_MAX_VISIBLE_ROWS: usize = 3;

/// Computes the target expanded height (DIP) for the Power panel based on visible Bluetooth rows.
pub fn power_panel_expanded_height(bt_row_count: usize) -> f64 {
    match bt_row_count.min(POWER_BLUETOOTH_MAX_VISIBLE_ROWS) {
        0 => dland_core::island_state::EXPANDED_HEIGHT,
        1 => 178.0,
        2 => 208.0,
        _ => 238.0,
    }
}

/// Display-ready row for a connected Bluetooth peripheral inside the expanded Power panel.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct BluetoothBatteryRowRender {
    pub glyph: String,
    pub name: String,
    pub percent: u8,
    pub is_low: bool,
    pub is_critical: bool,
}

#[derive(Debug, Clone)]
pub struct PowerRenderView {
    pub percent: u8,
    pub has_battery: bool,
    pub ac_online: bool,
    pub energy_saver: bool,
    pub status_line: String,
    pub detail_line: String,
    pub bluetooth_section_title: String,
    pub bluetooth_devices: Vec<BluetoothBatteryRowRender>,
    pub bluetooth_overflow_count: usize,
    pub bluetooth_page_index: usize,
    pub bluetooth_page_count: usize,
}

/// Expanded System Resource Monitor panel view (CPU, physical memory, RX/TX rates, 30s trend).
#[derive(Debug, Clone, PartialEq)]
pub struct SystemMonitorRenderView {
    pub title: String,
    pub status_badge: String,
    pub active_capsule_metric: SystemMonitorCapsuleMetric,
    pub capsule_toggle_label: String,
    pub cpu_label: String,
    pub cpu_percent: f32,
    pub cpu_value_text: String,
    pub memory_label: String,
    pub memory_percent: f32,
    pub memory_value_text: String,
    pub memory_detail_text: String,
    pub network_label: String,
    pub net_down_text: String,
    pub net_up_text: String,
    pub trend_label: String,
    pub cpu_history: Vec<f32>,
    pub memory_history: Vec<f32>,
}

/// Shared pure-Rust layout geometry for the expanded System Monitor panel.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SystemMonitorPanelLayout {
    pub header_title: RectF64,
    pub status_badge: RectF64,
    pub capsule_toggle_btn: RectF64,
    pub task_manager_btn: RectF64,
    pub cpu_card: RectF64,
    pub memory_card: RectF64,
    pub network_card: RectF64,
    pub trend_label: RectF64,
    pub trend_chart: RectF64,
}

/// Computes non-overlapping rects for the expanded System Monitor panel.
pub fn compute_system_monitor_panel_layout(body: RectF64) -> SystemMonitorPanelLayout {
    let left_x = body.left + 18.0;
    let right_x = body.right - 18.0;
    let width = (right_x - left_x).max(96.0);

    let btn_gap = 6.0;
    let tm_w = 22.0;
    let task_manager_btn = RectF64::from_xywh(right_x - tm_w, body.top + 11.0, tm_w, 20.0);

    let toggle_w = 72.0_f64.min(width * 0.24);
    let capsule_toggle_btn = RectF64::from_xywh(
        task_manager_btn.left - btn_gap - toggle_w,
        body.top + 11.0,
        toggle_w,
        20.0,
    );

    let badge_w = 52.0_f64.min(width * 0.18);
    let status_badge = RectF64::from_xywh(
        capsule_toggle_btn.left - btn_gap - badge_w,
        body.top + 12.0,
        badge_w,
        18.0,
    );
    let header_title = RectF64::from_xywh(
        left_x,
        body.top + 11.0,
        (status_badge.left - 8.0 - left_x).max(40.0),
        20.0,
    );

    let gap = 8.0;
    let card_w = ((width - gap * 2.0) / 3.0).max(40.0);
    let card_top = body.top + 38.0;
    let card_h = 56.0;
    let cpu_card = RectF64::from_xywh(left_x, card_top, card_w, card_h);
    let memory_card = RectF64::from_xywh(cpu_card.right + gap, card_top, card_w, card_h);
    let network_card = RectF64::from_xywh(memory_card.right + gap, card_top, card_w, card_h);

    let trend_label = RectF64::from_xywh(left_x, card_top + card_h + 6.0, width, 15.0);
    let chart_top = trend_label.bottom + 4.0;
    let chart_h = (body.bottom - 12.0 - chart_top).max(24.0);
    let trend_chart = RectF64::from_xywh(left_x, chart_top, width, chart_h);

    SystemMonitorPanelLayout {
        header_title,
        status_badge,
        capsule_toggle_btn,
        task_manager_btn,
        cpu_card,
        memory_card,
        network_card,
        trend_label,
        trend_chart,
    }
}

/// Shared hit-test + draw geometry for expanded media transport buttons & output device pill.
#[derive(Debug, Clone, Copy)]
pub struct MediaControlsLayout {
    pub prev: RectF64,
    pub play_pause: RectF64,
    pub next: RectF64,
    pub output_pill: RectF64,
}

pub fn compute_media_controls_layout(body: RectF64) -> MediaControlsLayout {
    let btn_size = 28.0;
    let gap = 10.0;
    let bottom_y = body.bottom - 38.0;
    let left_start = body.left + 114.0;
    let prev = RectF64::from_xywh(left_start, bottom_y, btn_size, btn_size);
    let play_pause = RectF64::from_xywh(prev.right + gap, bottom_y, btn_size + 4.0, btn_size);
    let next = RectF64::from_xywh(play_pause.right + gap, bottom_y, btn_size, btn_size);
    let pill_left = (next.right + 14.0).min(body.right - 22.0);
    let pill_w = (body.right - 20.0 - pill_left).max(0.0);
    let output_pill = RectF64::from_xywh(pill_left, bottom_y + 2.0, pill_w, btn_size - 4.0);
    MediaControlsLayout {
        prev,
        play_pause,
        next,
        output_pill,
    }
}

/// Shared hit-test + draw geometry for expanded Shelf rows (Clipboard / Files).
#[derive(Debug, Clone, Copy)]
pub struct ShelfRowLayout {
    pub row: RectF64,
    pub pin_btn: RectF64,
    pub del_btn: RectF64,
}

#[derive(Debug, Clone)]
pub struct ShelfPanelLayout {
    pub rows: Vec<ShelfRowLayout>,
    pub clear_btn: RectF64,
    pub page_badge: RectF64,
    pub scroll_track: RectF64,
}

pub const SHELF_VISIBLE_ROWS: usize = 3;

pub fn compute_shelf_panel_layout(body: RectF64, item_count: usize) -> ShelfPanelLayout {
    let clear_btn = RectF64::from_xywh(body.right - 74.0, body.top + 14.0, 54.0, 22.0);
    let page_badge = RectF64::from_xywh(clear_btn.left - 50.0, clear_btn.top, 44.0, 22.0);
    let shown = item_count.min(SHELF_VISIBLE_ROWS);
    let mut rows = Vec::with_capacity(shown);
    let row_h = 27.0;
    let row_gap = 5.0;
    let start_y = body.top + 42.0;
    let left = body.left + 18.0;
    let row_w = (body.width() - 36.0).max(40.0);
    let track_h = (SHELF_VISIBLE_ROWS as f64) * row_h + ((SHELF_VISIBLE_ROWS - 1) as f64) * row_gap;
    let scroll_track = RectF64::from_xywh(body.right - 10.0, start_y, 3.0, track_h);
    for idx in 0..shown {
        let y = start_y + (idx as f64) * (row_h + row_gap);
        let row = RectF64::from_xywh(left, y, row_w, row_h);
        let del_btn = RectF64::from_xywh(row.right - 24.0, y + 3.0, 20.0, 20.0);
        let pin_btn = RectF64::from_xywh(del_btn.left - 24.0, y + 3.0, 20.0, 20.0);
        rows.push(ShelfRowLayout {
            row,
            pin_btn,
            del_btn,
        });
    }
    ShelfPanelLayout {
        rows,
        clear_btn,
        page_badge,
        scroll_track,
    }
}

/// Computes the proportional scrollbar thumb inside `track` for a multi-page storage panel.
/// Returns `None` when `page_count <= 1` or the track has zero extent.
pub fn compute_scroll_thumb(
    track: RectF64,
    page_index: usize,
    page_count: usize,
    vertical: bool,
) -> Option<RectF64> {
    if page_count <= 1 {
        return None;
    }
    let clamped_page = page_index.min(page_count - 1);
    let max_page = (page_count - 1) as f64;
    let progress = clamped_page as f64 / max_page;
    if vertical {
        let h = track.height();
        if h <= 0.0 || track.width() <= 0.0 {
            return None;
        }
        let thumb_h = (h / page_count as f64).clamp(14.0_f64.min(h), h);
        let top = track.top + (h - thumb_h) * progress;
        Some(RectF64::from_xywh(track.left, top, track.width(), thumb_h))
    } else {
        let w = track.width();
        if w <= 0.0 || track.height() <= 0.0 {
            return None;
        }
        let thumb_w = (w / page_count as f64).clamp(24.0_f64.min(w), w);
        let left = track.left + (w - thumb_w) * progress;
        Some(RectF64::from_xywh(left, track.top, thumb_w, track.height()))
    }
}

/// Computes an aspect-preserving letterboxed rectangle centered inside `container`
/// for a source image of size `src_w × src_h`.
pub fn compute_aspect_fit_rect(container: RectF64, src_w: u32, src_h: u32) -> RectF64 {
    let cw = container.width().max(0.0);
    let ch = container.height().max(0.0);
    if cw <= 0.0 || ch <= 0.0 || src_w == 0 || src_h == 0 {
        return container;
    }
    let sw = src_w as f64;
    let sh = src_h as f64;
    let scale = (cw / sw).min(ch / sh);
    let draw_w = sw * scale;
    let draw_h = sh * scale;
    let left = container.left + (cw - draw_w) * 0.5;
    let top = container.top + (ch - draw_h) * 0.5;
    RectF64::from_xywh(left, top, draw_w, draw_h)
}

/// Row-vector scale-then-translate transform mapping album cover `[0..src_w]x[0..src_h]` onto `body`.
/// In Direct2D (`p * S * T`), scaling MUST precede translation so `body.left/top` are not scaled.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CoverBlurTransform {
    pub scale_x: f32,
    pub scale_y: f32,
    pub tx: f32,
    pub ty: f32,
}

impl CoverBlurTransform {
    /// Applies `p * Scale(scale_x, scale_y) * Translation(tx, ty)`.
    pub fn apply(self, x: f32, y: f32) -> (f32, f32) {
        (x * self.scale_x + self.tx, y * self.scale_y + self.ty)
    }
}

pub fn compute_cover_blur_transform(body: RectF64, src_w: u32, src_h: u32) -> CoverBlurTransform {
    let sw = src_w.max(1) as f32;
    let sh = src_h.max(1) as f32;
    CoverBlurTransform {
        scale_x: (body.width() as f32 / sw).max(0.01),
        scale_y: (body.height() as f32 / sh).max(0.01),
        tx: body.left as f32,
        ty: body.top as f32,
    }
}

/// Single quota pool display row for the expanded AGY Monitor card.
#[derive(Debug, Clone)]
pub struct AgyPoolRenderRow {
    pub name: String,
    pub pct_5h: Option<u8>,
    pub reset_5h: String,
    pub tone_5h: Rgba,
    pub pct_weekly: Option<u8>,
    pub reset_weekly: String,
    pub tone_weekly: Rgba,
}

/// One colored segment of the AGY context-window breakdown bar.
/// `fraction` is this category's share of the **used** portion (`sum == 1.0`).
#[derive(Debug, Clone)]
pub struct AgyContextSliceRender {
    pub fraction: f32,
    pub color: Rgba,
}

/// Normalizes positive per-category token counts into shares of the used portion (`sum == 1.0`),
/// so rendering `used_w * slice.fraction` never double-multiplies by overall context occupancy.
pub fn compute_agy_context_slice_fractions(tokens: &[i64]) -> Vec<f32> {
    let total: i64 = tokens
        .iter()
        .copied()
        .filter(|&t| t > 0)
        .fold(0i64, i64::saturating_add);
    if total <= 0 {
        return Vec::new();
    }
    let denom = total as f64;
    tokens
        .iter()
        .copied()
        .filter(|&t| t > 0)
        .map(|t| (t as f64 / denom).clamp(0.0, 1.0) as f32)
        .collect()
}

/// One compact local telemetry metric card in the middle row of the expanded AGY panel.
#[derive(Debug, Clone, PartialEq)]
pub struct AgyMetricCardRender {
    pub label: String,
    pub value: String,
    pub detail: String,
    pub accent: Option<Rgba>,
}

/// Compact checklist progress indicator persisted in the expanded AGY panel.
#[derive(Debug, Clone, PartialEq)]
pub struct AgyChecklistRender {
    pub label: String,
    pub progress: f32,
    pub has_issues: bool,
}

/// One legend item underneath the AGY context-window segmented bar.
#[derive(Debug, Clone, PartialEq)]
pub struct AgyContextLegendItem {
    pub label: String,
    pub value: String,
    pub color: Rgba,
}

/// Shared pure-Rust layout geometry for the redesigned AGY expanded panel.
#[derive(Debug, Clone)]
pub struct AgyPanelLayout {
    pub status_pill: RectF64,
    pub refresh_btn: RectF64,
    pub settings_btn: RectF64,
    pub header_title: RectF64,
    pub metric_cards: Vec<RectF64>,
    pub secondary_strip: RectF64,
    pub context_label_left: RectF64,
    pub context_meta_right: RectF64,
    pub context_bar: RectF64,
    pub legend_items: Vec<RectF64>,
}

/// Computes non-overlapping rects for all sections of the redesigned AGY expanded panel.
pub fn compute_agy_panel_layout(
    body: RectF64,
    card_count: usize,
    has_status_pill: bool,
    has_context_meta_right: bool,
    legend_count: usize,
) -> AgyPanelLayout {
    let left_x = body.left + 18.0;
    let right_x = body.right - 18.0;
    let width = (right_x - left_x).max(80.0);

    let btn_size = 20.0;
    let btn_gap = 6.0;
    let btn_top = body.top + 12.0;
    let settings_btn = RectF64::from_xywh(right_x - btn_size, btn_top, btn_size, btn_size);
    let refresh_btn = RectF64::from_xywh(
        settings_btn.left - btn_gap - btn_size,
        btn_top,
        btn_size,
        btn_size,
    );

    let pill_right = refresh_btn.left - btn_gap;
    let pill_w = if has_status_pill {
        84.0_f64.min((pill_right - left_x - 48.0).max(0.0))
    } else {
        0.0
    };
    let status_pill = RectF64::from_xywh(pill_right - pill_w, btn_top, pill_w, 20.0);
    let title_right = if has_status_pill && pill_w > 0.0 {
        (status_pill.left - 8.0).max(left_x + 40.0)
    } else {
        (refresh_btn.left - 8.0).max(left_x + 40.0)
    };
    let header_title = RectF64::from_xywh(
        left_x,
        body.top + 11.0,
        (title_right - left_x).max(0.0),
        22.0,
    );

    let shown_cards = card_count.min(3);
    let mut metric_cards = Vec::with_capacity(shown_cards);
    if shown_cards > 0 {
        let gap = 8.0;
        let card_w =
            ((width - gap * (shown_cards.saturating_sub(1)) as f64) / shown_cards as f64).max(40.0);
        let card_top = body.top + 39.0;
        let card_h = 46.0;
        for idx in 0..shown_cards {
            let x = left_x + (idx as f64) * (card_w + gap);
            metric_cards.push(RectF64::from_xywh(x, card_top, card_w, card_h));
        }
    }

    let secondary_strip = RectF64::from_xywh(left_x, body.top + 91.0, width, 20.0);

    let ctx_top = body.top + 117.0;
    let (context_label_left, context_meta_right) = if has_context_meta_right {
        let left_w = (width * 0.54).max(60.0);
        let gap = 6.0;
        let right_w = (width - left_w - gap).max(0.0);
        (
            RectF64::from_xywh(left_x, ctx_top, left_w, 17.0),
            RectF64::from_xywh(left_x + left_w + gap, ctx_top, right_w, 17.0),
        )
    } else {
        (
            RectF64::from_xywh(left_x, ctx_top, width, 17.0),
            RectF64::from_xywh(right_x, ctx_top, 0.0, 17.0),
        )
    };

    let context_bar = RectF64::from_xywh(left_x, body.top + 138.0, width, 9.0);

    let shown_legend = legend_count.min(4);
    let mut legend_items = Vec::with_capacity(shown_legend);
    if shown_legend > 0 {
        let gap = 6.0;
        let item_w = ((width - gap * (shown_legend.saturating_sub(1)) as f64)
            / shown_legend as f64)
            .max(36.0);
        let legend_top = body.top + 153.0;
        for idx in 0..shown_legend {
            let x = left_x + (idx as f64) * (item_w + gap);
            legend_items.push(RectF64::from_xywh(x, legend_top, item_w, 18.0));
        }
    }

    AgyPanelLayout {
        status_pill,
        refresh_btn,
        settings_btn,
        header_title,
        metric_cards,
        secondary_strip,
        context_label_left,
        context_meta_right,
        context_bar,
        legend_items,
    }
}

/// Expanded AGY (Antigravity) Monitor panel view (zero PII).
#[derive(Debug, Clone)]
pub struct AgyRenderView {
    pub title: String,
    pub model_badge: String,
    pub status_pill: String,
    pub is_running: bool,
    pub agent_state: AgyAgentState,
    pub has_data: bool,
    pub empty_hint: String,
    pub metrics: Vec<AgyMetricCardRender>,
    pub checklist: Option<AgyChecklistRender>,
    pub activity_summary: String,
    pub quota_summary: String,
    pub pools: Vec<AgyPoolRenderRow>,
    pub context_label: String,
    pub context_meta_right: String,
    pub context_fraction: Option<f32>,
    pub context_tone_color: Rgba,
    pub context_slices: Vec<AgyContextSliceRender>,
    pub context_legend: Vec<AgyContextLegendItem>,
}

/// Visible card count in the expanded Screenshot Storage Gallery.
pub const SCREENSHOT_GALLERY_VISIBLE_CARDS: usize = 3;

#[derive(Debug, Clone)]
pub struct ScreenshotGalleryItem {
    pub id: u64,
    pub size_label: String,
    pub file_name: String,
    pub pinned: bool,
    pub thumb: Option<ThumbnailPreview>,
}

#[derive(Debug, Clone)]
pub struct ScreenshotGalleryView {
    pub title: String,
    pub empty_hint: String,
    pub clear_label: String,
    pub page_index: usize,
    pub page_count: usize,
    pub items: Vec<ScreenshotGalleryItem>,
}

#[derive(Debug, Clone, Copy)]
pub struct ScreenshotCardLayout {
    pub card: RectF64,
    pub thumb: RectF64,
    pub pin_btn: RectF64,
    pub del_btn: RectF64,
}

#[derive(Debug, Clone)]
pub struct ScreenshotGalleryLayout {
    pub cards: Vec<ScreenshotCardLayout>,
    pub clear_btn: RectF64,
    pub page_badge: RectF64,
    pub scroll_track: RectF64,
}

pub fn compute_screenshot_gallery_layout(
    body: RectF64,
    item_count: usize,
) -> ScreenshotGalleryLayout {
    let clear_btn = RectF64::from_xywh(body.right - 72.0, body.top + 13.0, 52.0, 22.0);
    let page_badge = RectF64::from_xywh(clear_btn.left - 50.0, clear_btn.top, 44.0, 22.0);
    let shown = item_count.min(SCREENSHOT_GALLERY_VISIBLE_CARDS);
    let mut cards = Vec::with_capacity(shown);

    let left = body.left + 18.0;
    let total_w = (body.width() - 36.0).max(90.0);
    let gap = 8.0;
    let cols = SCREENSHOT_GALLERY_VISIBLE_CARDS as f64;
    let card_w = ((total_w - gap * (cols - 1.0)) / cols).max(36.0);
    let card_top = body.top + 42.0;
    let card_h = (body.bottom - card_top - 14.0).max(48.0);
    let scroll_track = RectF64::from_xywh(left, body.bottom - 8.0, total_w, 3.0);

    for idx in 0..shown {
        let x = left + (idx as f64) * (card_w + gap);
        let card = RectF64::from_xywh(x, card_top, card_w, card_h);
        let thumb = RectF64::from_xywh(
            card.left + 4.0,
            card.top + 4.0,
            (card.width() - 8.0).max(16.0),
            (card.height() - 26.0).max(16.0),
        );
        let del_btn = RectF64::from_xywh(card.right - 21.0, card.bottom - 20.0, 17.0, 17.0);
        let pin_btn = RectF64::from_xywh(del_btn.left - 19.0, card.bottom - 20.0, 17.0, 17.0);
        cards.push(ScreenshotCardLayout {
            card,
            thumb,
            pin_btn,
            del_btn,
        });
    }

    ScreenshotGalleryLayout {
        cards,
        clear_btn,
        page_badge,
        scroll_track,
    }
}

/// Snapshot consumed by a [`RenderBackend`] for one frame.
#[derive(Debug, Clone)]
pub struct IslandFrameState {
    pub body_rect: RectF64,
    pub corner_radius: f64,
    pub split_rect: Option<RectF64>,
    pub split_scale: f64,
    pub hovered_split: bool,
    pub toolbar: Option<ToolbarRenderState>,
    pub rolling_clock_chars: Vec<RollingChar>,
    pub expanded_clock: Option<ExpandedClockView>,
    pub screenshot_thumbnail: Option<ThumbnailPreview>,
    pub screenshot_gallery_view: Option<ScreenshotGalleryView>,
    pub privacy_dots: PrivacyDotsView,
    pub media_view: Option<MediaRenderView>,
    /// True only when the Expanded body itself should show the Media card (prevents hijacking Clock/Screenshot).
    pub show_expanded_media: bool,
    pub shelf_view: Option<ShelfRenderView>,
    pub weather_view: Option<WeatherRenderView>,
    pub power_view: Option<PowerRenderView>,
    pub system_monitor_view: Option<SystemMonitorRenderView>,
    pub agy_view: Option<AgyRenderView>,
    pub palette: ThemePalette,
    pub activities: ActivitySet,
    pub expanded: bool,
    pub expand_progress: f64,
    pub dot_mode: bool,
    pub content_opacity: f64,
    pub absorption_pulse: f64,
    pub absorption_color: Rgba,
    pub drop_hover_glow: f64,
    pub drop_hover_label: String,
    pub morph_energy: f64,
    pub dpi_scale: f64,
}

/// Abstract island renderer implemented via DirectComposition on Windows (M1).
pub trait RenderBackend {
    type Error;

    fn render_frame(&mut self, state: &IslandFrameState) -> Result<(), Self::Error>;
    fn resize(
        &mut self,
        width_px: u32,
        height_px: u32,
        effective_dpi: f32,
    ) -> Result<(), Self::Error>;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn aspect_fit_preserves_landscape_portrait_and_square_ratios() {
        let box_rect = RectF64::from_xywh(22.0, 22.0, 140.0, 100.0);

        let land = compute_aspect_fit_rect(box_rect, 1600, 900);
        assert!((land.width() - 140.0).abs() < 1e-6);
        assert!((land.height() - 78.75).abs() < 1e-6);
        assert!((land.left - 22.0).abs() < 1e-6);
        assert!((land.center_y() - box_rect.center_y()).abs() < 1e-6);

        let port = compute_aspect_fit_rect(box_rect, 300, 600);
        assert!((port.width() - 50.0).abs() < 1e-6);
        assert!((port.height() - 100.0).abs() < 1e-6);
        assert!((port.top - 22.0).abs() < 1e-6);
        assert!((port.center_x() - box_rect.center_x()).abs() < 1e-6);

        let zero = compute_aspect_fit_rect(box_rect, 0, 100);
        assert_eq!(zero, box_rect);
    }

    #[test]
    fn media_and_shelf_layouts_stay_within_expanded_body() {
        let body = RectF64::from_xywh(10.0, 10.0, 420.0, 148.0);
        let mc = compute_media_controls_layout(body);
        assert!(mc.prev.right < mc.play_pause.left);
        assert!(mc.play_pause.right < mc.next.left);
        assert!(mc.next.right < mc.output_pill.left);
        assert!(mc.output_pill.right <= body.right);

        let shelf = compute_shelf_panel_layout(body, 5);
        assert_eq!(shelf.rows.len(), SHELF_VISIBLE_ROWS);
        assert!(shelf.clear_btn.right <= body.right);
        for row in &shelf.rows {
            assert!(row.row.bottom <= body.bottom);
            assert!(row.pin_btn.right < row.del_btn.left);
        }
    }

    #[test]
    fn cover_blur_transform_maps_cover_corners_exactly_onto_centered_body() {
        let body = RectF64::from_xywh(180.0, 14.0, 420.0, 148.0);
        let xf = compute_cover_blur_transform(body, 96, 96);
        let (x0, y0) = xf.apply(0.0, 0.0);
        let (x1, y1) = xf.apply(96.0, 96.0);
        assert!((x0 - 180.0).abs() < 1e-3);
        assert!((y0 - 14.0).abs() < 1e-3);
        assert!((x1 - 600.0).abs() < 1e-3);
        assert!((y1 - 162.0).abs() < 1e-3);
    }

    #[test]
    fn agy_context_slice_fractions_preserve_proportions_at_low_and_overflow_usage() {
        // E.g. 20% context usage (30K chat + 10K tools out of 200K max):
        // slices must sum to 1.0 of used_w (0.75 and 0.25), NOT 0.15 and 0.05.
        let low = compute_agy_context_slice_fractions(&[30_000, 10_000, 0, -5]);
        assert_eq!(low.len(), 2);
        assert!((low[0] - 0.75).abs() < 1e-6);
        assert!((low[1] - 0.25).abs() < 1e-6);

        // Overflow (180K + 60K = 240K > 200K max) still sums cleanly to 1.0.
        let over = compute_agy_context_slice_fractions(&[180_000, 60_000]);
        assert!((over.iter().sum::<f32>() - 1.0).abs() < 1e-6);
        assert!((over[0] - 0.75).abs() < 1e-6);
    }

    #[test]
    fn screenshot_gallery_layout_stays_within_expanded_body() {
        let body = RectF64::from_xywh(10.0, 10.0, 420.0, 140.0);
        let gl = compute_screenshot_gallery_layout(body, 5);
        assert_eq!(gl.cards.len(), SCREENSHOT_GALLERY_VISIBLE_CARDS);
        assert!(gl.clear_btn.right <= body.right);
        for (i, card) in gl.cards.iter().enumerate() {
            assert!(card.card.bottom <= body.bottom);
            assert!(card.pin_btn.right < card.del_btn.left);
            if i > 0 {
                assert!(gl.cards[i - 1].card.right < card.card.left);
            }
        }
    }

    #[test]
    fn storage_pagination_badges_and_scroll_thumbs_stay_inside_body() {
        for width in [380.0, 420.0] {
            let body = RectF64::from_xywh(10.0, 10.0, width, 140.0);

            let shelf = compute_shelf_panel_layout(body, 3);
            assert!(shelf.page_badge.left > body.left + 20.0);
            assert!(shelf.page_badge.right < shelf.clear_btn.left);
            assert!(shelf.scroll_track.left > shelf.rows[0].row.right);
            assert!(shelf.scroll_track.right < body.right);
            assert!(shelf.scroll_track.bottom <= body.bottom);
            assert!(compute_scroll_thumb(shelf.scroll_track, 0, 1, true).is_none());
            let v_first = compute_scroll_thumb(shelf.scroll_track, 0, 17, true).unwrap();
            let v_last = compute_scroll_thumb(shelf.scroll_track, 16, 17, true).unwrap();
            assert!((v_first.top - shelf.scroll_track.top).abs() < 1e-6);
            assert!((v_last.bottom - shelf.scroll_track.bottom).abs() < 1e-6);
            assert!(v_first.top < v_last.top);

            let gl = compute_screenshot_gallery_layout(body, 3);
            assert!(gl.page_badge.left > body.left + 20.0);
            assert!(gl.page_badge.right < gl.clear_btn.left);
            assert!(gl.scroll_track.top > gl.cards[0].card.bottom);
            assert!(gl.scroll_track.bottom < body.bottom);
            assert!(compute_scroll_thumb(gl.scroll_track, 0, 1, false).is_none());
            let h_first = compute_scroll_thumb(gl.scroll_track, 0, 8, false).unwrap();
            let h_last = compute_scroll_thumb(gl.scroll_track, 7, 8, false).unwrap();
            assert!((h_first.left - gl.scroll_track.left).abs() < 1e-6);
            assert!((h_last.right - gl.scroll_track.right).abs() < 1e-6);
            assert!(h_first.left < h_last.left);
        }
    }

    #[test]
    fn agy_panel_layout_fits_cleanly_without_overlap_across_widths() {
        for width in [380.0, 420.0, 520.0] {
            let body = RectF64::from_xywh(
                10.0,
                10.0,
                width,
                dland_core::island_state::EXPANDED_HEIGHT_AGY,
            );
            let lay = compute_agy_panel_layout(body, 3, true, true, 4);

            assert!(lay.header_title.left >= body.left);
            assert!(lay.header_title.right < lay.status_pill.left);
            assert!(lay.status_pill.right < lay.refresh_btn.left);
            assert!(lay.refresh_btn.right < lay.settings_btn.left);
            assert!(lay.settings_btn.right <= body.right);

            assert_eq!(lay.metric_cards.len(), 3);
            for (i, card) in lay.metric_cards.iter().enumerate() {
                assert!(card.top > lay.header_title.bottom);
                assert!(card.bottom < lay.secondary_strip.top);
                if i > 0 {
                    assert!(lay.metric_cards[i - 1].right < card.left);
                }
            }
            assert!(lay.metric_cards[2].right <= body.right);

            assert!(lay.secondary_strip.bottom < lay.context_label_left.top);
            assert!(lay.context_label_left.right < lay.context_meta_right.left);
            assert!(lay.context_meta_right.right <= body.right);
            assert!(lay.context_label_left.bottom < lay.context_bar.top);
            assert!(lay.context_bar.bottom < lay.legend_items[0].top);

            assert_eq!(lay.legend_items.len(), 4);
            for (i, item) in lay.legend_items.iter().enumerate() {
                assert!(item.bottom < body.bottom);
                if i > 0 {
                    assert!(lay.legend_items[i - 1].right < item.left);
                }
            }
            assert!(lay.legend_items[3].right <= body.right);
        }

        // Without status pill or right-side context meta, title & context label span full width.
        let body = RectF64::from_xywh(
            0.0,
            0.0,
            420.0,
            dland_core::island_state::EXPANDED_HEIGHT_AGY,
        );
        let minimal = compute_agy_panel_layout(body, 0, false, false, 0);
        assert!(minimal.metric_cards.is_empty());
        assert!(minimal.legend_items.is_empty());
        assert!(minimal.header_title.right < minimal.refresh_btn.left);
        assert!(minimal.refresh_btn.right < minimal.settings_btn.left);
        assert!(minimal.settings_btn.right <= body.right);
        assert!((minimal.context_label_left.right - (body.right - 18.0)).abs() < 1e-6);
    }

    #[test]
    fn system_monitor_panel_layout_fits_without_overlap_across_widths() {
        for width in [380.0, 420.0, 520.0] {
            let body = RectF64::from_xywh(
                10.0,
                10.0,
                width,
                dland_core::island_state::EXPANDED_HEIGHT_SYSTEM_MONITOR,
            );
            let lay = compute_system_monitor_panel_layout(body);
            assert!(lay.header_title.left >= body.left);
            assert!(lay.header_title.right < lay.status_badge.left);
            assert!(lay.status_badge.right < lay.capsule_toggle_btn.left);
            assert!(lay.capsule_toggle_btn.right < lay.task_manager_btn.left);
            assert!(lay.task_manager_btn.right <= body.right);
            assert!(lay.cpu_card.top > lay.header_title.bottom);
            assert!(lay.cpu_card.right < lay.memory_card.left);
            assert!(lay.memory_card.right < lay.network_card.left);
            assert!(lay.network_card.right <= body.right);
            assert!(lay.trend_label.top > lay.cpu_card.bottom);
            assert!(lay.trend_chart.top > lay.trend_label.bottom);
            assert!(lay.trend_chart.bottom <= body.bottom);
        }
    }

    #[test]
    fn weather_and_power_panel_layouts_have_no_overlap_across_widths() {
        for width in [380.0, 440.0, 520.0] {
            let weather_body =
                RectF64::from_xywh(10.0, 10.0, width, dland_core::island_state::EXPANDED_HEIGHT);
            let w_enabled = compute_weather_panel_layout(weather_body, true);
            let w_refresh = w_enabled.refresh_btn.unwrap();
            let w_settings = w_enabled.settings_btn.unwrap();
            let w_chart = w_enabled.precip_chart.unwrap();
            assert!(w_enabled.open_settings_btn.is_none());
            assert!(w_chart.right < w_refresh.left);
            assert!(w_refresh.right < w_settings.left);
            assert!(w_settings.right <= weather_body.right);

            let w_disabled = compute_weather_panel_layout(weather_body, false);
            assert!(w_disabled.refresh_btn.is_none());
            assert!(w_disabled.settings_btn.is_none());
            let open_btn = w_disabled.open_settings_btn.unwrap();
            assert!(open_btn.left >= weather_body.left);
            assert!(open_btn.right <= weather_body.right);
            assert!(open_btn.bottom < weather_body.bottom);

            let power_body = RectF64::from_xywh(10.0, 10.0, width, 238.0);
            let p_lay = compute_power_panel_layout(power_body, true, true, 2);
            assert!(p_lay.status_line.right < p_lay.refresh_btn.left);
            assert!(p_lay.refresh_btn.right < p_lay.settings_btn.left);
            assert!(p_lay.settings_btn.right <= power_body.right);
            let bt_hdr = p_lay.bt_header_rect.unwrap();
            let bt_badge = p_lay.bt_page_badge.unwrap();
            assert!(bt_hdr.right < bt_badge.left);
            assert!(bt_badge.right <= power_body.right);

            let p_single = compute_power_panel_layout(power_body, true, true, 1);
            assert!(p_single.bt_page_badge.is_none());
            let p_no_bt = compute_power_panel_layout(power_body, false, false, 1);
            assert!(p_no_bt.divider_rect.is_none());
            assert!(p_no_bt.bt_header_rect.is_none());
        }
    }
}
