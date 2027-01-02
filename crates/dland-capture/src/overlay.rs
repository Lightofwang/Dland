//! Per-monitor `PerMonitorV2` WeChat-grade screenshot overlay with DWM/UIA snapping,
//! 15×15 pixel magnifier & `C` color picker, full non-destructive vector annotation suite,
//! Chinese IME inline text input, Undo/Redo, and `CF_DIBV5` + `PNG` clipboard export.
//!
//! Pure cross-platform interaction state (`OverlayInteractionState`) is compiled
//! unconditionally so toolbar layout, hit-testing, sub-bar style edits, preview geometry,
//! selection drags, undo/redo, keyboard shortcuts, and inline text/IME transitions are
//! unit-tested on both Linux and Windows hosts.

use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use dland_core::annotation::{
    Annotation, AnnotationDocument, AnnotationHandle, AnnotationKind, AnnotationStyle, ArrowStyle,
    AspectLock, MosaicMode, MosaicShape, PointF32, RectI32, ResizeHandle, Rgba, SelectionBox,
    WECHAT_PALETTE, snap_angle_15deg,
};
use dland_core::config::{ScreenshotConfig, ScreenshotFormat, ToolStylePreset, UiLanguage};
use dland_core::i18n::overlay_subbar_label;

use crate::beautify::{BeautifyOptions, BeautifyPreset, beautify_output_dimensions};
use crate::export::resolve_wic_output_format;
use crate::magnifier::ColorCopyFormat;
use crate::ocr::OcrExtraction;
use crate::text_input::InlineTextEditor;
use crate::{CaptureError, ScreenshotSessionState, ScreenshotTool};

pub const CAPTURE_OVERLAY_CLASS: &str = "DLAND_CAPTURE_OVERLAY_WND";

pub const TOOLBAR_BTN_W: i32 = 28;
pub const TOOLBAR_BTN_H: i32 = 28;
pub const TOOLBAR_GAP: i32 = 3;
pub const TOOLBAR_PAD_X: i32 = 8;
pub const TOOLBAR_PAD_Y: i32 = 6;
pub const SUBBAR_H: i32 = 34;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ToolbarAction {
    Tool(ScreenshotTool),
    Undo,
    Redo,
    Beautify,
    PrivacyRedact,
    Ocr,
    ScrollCapture,
    Pin,
    Save,
    SaveAs,
    Cancel,
    Done,
}

pub const TOOLBAR_ITEMS: &[(ToolbarAction, &str)] = &[
    (ToolbarAction::Tool(ScreenshotTool::Rect), "□"),
    (ToolbarAction::Tool(ScreenshotTool::Ellipse), "○"),
    (ToolbarAction::Tool(ScreenshotTool::Arrow), "↗"),
    (ToolbarAction::Tool(ScreenshotTool::Line), "╱"),
    (ToolbarAction::Tool(ScreenshotTool::Freehand), "✎"),
    (ToolbarAction::Tool(ScreenshotTool::Highlighter), "🖍"),
    (ToolbarAction::Tool(ScreenshotTool::Mosaic), "▦"),
    (ToolbarAction::Tool(ScreenshotTool::Text), "T"),
    (ToolbarAction::Tool(ScreenshotTool::StepBadge), "①"),
    (ToolbarAction::Undo, "↶"),
    (ToolbarAction::Redo, "↷"),
    (ToolbarAction::Beautify, "✨"),
    (ToolbarAction::PrivacyRedact, "🛡"),
    (ToolbarAction::Ocr, "文"),
    (ToolbarAction::ScrollCapture, "📜"),
    (ToolbarAction::Pin, "📌"),
    (ToolbarAction::Save, "💾"),
    (ToolbarAction::SaveAs, "📁"),
    (ToolbarAction::Cancel, "✕"),
    (ToolbarAction::Done, "✓"),
];

pub const STROKE_PRESETS: [f32; 3] = [2.0, 3.0, 6.0];
pub const ROUNDED_CORNER_RADIUS: f32 = 10.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum MosaicShapeMode {
    #[default]
    Rect,
    Brush,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SubbarPillKind {
    Filled,
    Dashed,
    CornerRadius,
    MosaicMode,
    MosaicShape,
    TextBgPill,
    ArrowStyle,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SubbarPill {
    pub kind: SubbarPillKind,
    pub rect: RectI32,
    pub label: &'static str,
    pub active: bool,
}

#[derive(Debug, Clone)]
pub enum DragMode {
    None,
    /// Selecting a new capture rectangle by mouse drag.
    SelectingNew {
        anchor: (i32, i32),
        moved: bool,
    },
    /// Resizing or moving the selection rectangle.
    ResizingSelection {
        handle: ResizeHandle,
        last_pt: (i32, i32),
    },
    /// Translating an already committed annotation.
    MovingAnnotation {
        before: Box<Annotation>,
        last_pt: PointF32,
    },
    /// Resizing or retargeting an interactive handle on a selected annotation.
    ResizingAnnotation {
        before: Box<Annotation>,
        handle: AnnotationHandle,
        anchor: PointF32,
    },
    /// Drawing a brand-new annotation preview.
    Drawing {
        tool: ScreenshotTool,
        start: PointF32,
        current: PointF32,
        points: Vec<PointF32>,
    },
    /// Vertically panning a tall stitched long screenshot in post-stitch review mode.
    PanningStitched {
        last_y: i32,
    },
}

/// Platform-neutral keyboard modifier state passed into pure overlay interaction methods.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct OverlayModifiers {
    pub shift: bool,
    pub ctrl: bool,
}

/// Platform-neutral logical key identifiers handled by `OverlayInteractionState::on_key_down`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OverlayKey {
    Escape,
    Tab,
    Return,
    Delete,
    Backspace,
    Left,
    Right,
    Up,
    Down,
    PageUp,
    PageDown,
    Home,
    End,
    Char(u8),
}

/// Platform side-effect requested by a pure overlay interaction transition.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OverlayEffect {
    FinishCapture {
        save_to_disk: bool,
        save_as: bool,
        pin_mode: bool,
    },
    RunOcrAndQr,
    RunPrivacyRedact,
    CopyColorAtCursor,
    RunScrollCapture(RectI32),
    CancelSession,
}

/// Granularity of overlay monitor invalidation emitted by `OverlayInteractionState`
/// and executed by `execute_post_actions`.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum InvalidationScope {
    /// No overlay monitor needs to be repainted.
    #[default]
    None,
    /// Only the currently active monitor (`active_monitor`) needs to be repainted.
    ActiveOnly,
    /// Two specific monitors (e.g. previous and new `active_monitor` during a cross-monitor
    /// transition in `Selecting` mode) need to be repainted.
    Monitors(usize, usize),
    /// Every monitor overlay window needs to be repainted.
    All,
}

impl InvalidationScope {
    /// Combines two invalidation scopes within the same event cycle without dropping any dirty
    /// monitor.
    pub fn merge(self, other: Self) -> Self {
        match (self, other) {
            (Self::None, x) | (x, Self::None) => x,
            (Self::All, _) | (_, Self::All) => Self::All,
            (Self::ActiveOnly, Self::ActiveOnly) => Self::ActiveOnly,
            (Self::Monitors(a, b), Self::Monitors(c, d)) => {
                let mut unique = [0usize; 2];
                let mut count = 0usize;
                for m in [a, b, c, d] {
                    if !unique[..count].contains(&m) {
                        if count == 2 {
                            return Self::All;
                        }
                        unique[count] = m;
                        count += 1;
                    }
                }
                if count == 1 {
                    Self::Monitors(unique[0], unique[0])
                } else {
                    Self::Monitors(unique[0], unique[1])
                }
            }
            (Self::ActiveOnly, Self::Monitors(_, _)) | (Self::Monitors(_, _), Self::ActiveOnly) => {
                Self::All
            }
        }
    }

    /// Returns `true` if at least one monitor needs to be repainted.
    pub fn needs_invalidation(self) -> bool {
        self != Self::None
    }

    /// Invokes `f` once for each deduplicated, in-bounds monitor index targeted by this scope.
    pub fn for_each_target(
        self,
        active_monitor: usize,
        monitor_count: usize,
        mut f: impl FnMut(usize),
    ) {
        match self {
            Self::None => {}
            Self::ActiveOnly => {
                if active_monitor < monitor_count {
                    f(active_monitor);
                }
            }
            Self::Monitors(a, b) => {
                if a < monitor_count {
                    f(a);
                }
                if b != a && b < monitor_count {
                    f(b);
                }
            }
            Self::All => {
                for idx in 0..monitor_count {
                    f(idx);
                }
            }
        }
    }
}

/// Platform-neutral command returned by pure `OverlayInteractionState` transitions.
/// The Win32 `OverlaySession` maps these flags into `OverlayPostActions` and native handlers.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct OverlayCommand {
    pub invalidation: InvalidationScope,
    pub set_capture: bool,
    pub release_capture: bool,
    pub update_ime: bool,
    pub arm_toast_timer: bool,
    pub effect: Option<OverlayEffect>,
}

impl OverlayCommand {
    /// Merges `scope` into this command's invalidation scope.
    pub fn invalidate(&mut self, scope: InvalidationScope) {
        self.invalidation = self.invalidation.merge(scope);
    }

    /// Returns `true` if this command requests invalidating at least one monitor.
    pub fn needs_invalidate(&self) -> bool {
        self.invalidation.needs_invalidation()
    }
}

/// Tracks a zero-/minimal-drag annotation committed by the first click of a potential
/// Win32 double-click (`WM_LBUTTONDOWN` -> `WM_LBUTTONUP` -> `WM_LBUTTONDBLCLK`) so
/// `on_lbutton_dblclk` can undo a stray dot or step badge before finishing capture.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct PendingClickAnnotation {
    id: u64,
    doc_revision: u64,
    click_pos: (i32, i32),
}

/// Pure cross-platform state for reviewing and annotating a stitched long screenshot
/// inside a scrollable viewport without allocating GPU textures taller than the monitor.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct StitchedReviewState {
    pub origin_selection: RectI32,
    pub image_width: u32,
    pub image_height: u32,
    pub viewport_rect: RectI32,
    pub scroll_y: i32,
    pub frames_merged: usize,
    pub was_hdr_tonemapped: bool,
}

impl StitchedReviewState {
    /// Computes a centered viewport rectangle inside `mon_bounds` leaving room for the
    /// floating annotation toolbar and top status toast.
    pub fn compute_viewport_rect(mon_bounds: RectI32, image_w: u32, image_h: u32) -> RectI32 {
        let max_w = (mon_bounds.width - 80).max(120);
        let max_h = (mon_bounds.height - 150).max(120);
        let vw = (image_w as i32).clamp(16, max_w);
        let vh = (image_h as i32).clamp(24, max_h);
        let vx = mon_bounds.x + (mon_bounds.width - vw) / 2;
        let vy = mon_bounds.y + ((mon_bounds.height - 84 - vh) / 2).max(28);
        RectI32::new(vx, vy, vw, vh)
    }

    pub fn max_scroll_y(&self) -> i32 {
        (self.image_height as i32 - self.viewport_rect.height).max(0)
    }

    pub fn scroll_by(&mut self, delta_y: i32) -> bool {
        self.scroll_to(self.scroll_y.saturating_add(delta_y))
    }

    pub fn scroll_to(&mut self, y: i32) -> bool {
        let clamped = y.clamp(0, self.max_scroll_y());
        if clamped != self.scroll_y {
            self.scroll_y = clamped;
            true
        } else {
            false
        }
    }

    /// Returns the visible image-space slice `(0, scroll_y, vw, vh)` clamped to the stitched image.
    pub fn visible_image_rect(&self) -> RectI32 {
        let vw = self.viewport_rect.width.min(self.image_width as i32).max(1);
        let vh = self
            .viewport_rect
            .height
            .min(self.image_height as i32)
            .max(1);
        let sy = self.scroll_y.clamp(0, self.max_scroll_y());
        RectI32::new(0, sy, vw, vh)
    }

    /// Returns the virtual-coordinate scrollbar thumb rect along the right inside edge of the
    /// viewport when the stitched image is taller than the viewport.
    pub fn scrollbar_thumb_rect(&self) -> Option<RectI32> {
        let max_scroll = self.max_scroll_y();
        if max_scroll <= 0 || self.image_height == 0 {
            return None;
        }
        let track_pad = 6;
        let track_h = (self.viewport_rect.height - track_pad * 2).max(24);
        let thumb_h = ((track_h as i64 * self.viewport_rect.height as i64)
            / self.image_height as i64)
            .clamp(24, track_h as i64) as i32;
        let travel = (track_h - thumb_h).max(1);
        let thumb_y = self.viewport_rect.y
            + track_pad
            + ((self.scroll_y as i64 * travel as i64) / max_scroll as i64) as i32;
        let thumb_w = 6;
        let thumb_x = self.viewport_rect.right() - thumb_w - 4;
        Some(RectI32::new(thumb_x, thumb_y, thumb_w, thumb_h))
    }

    /// Returns current vertical scroll progress as `0..=100`.
    pub fn scroll_percent(&self) -> u32 {
        let max_scroll = self.max_scroll_y();
        if max_scroll <= 0 {
            100
        } else {
            ((self.scroll_y as u64 * 100) / max_scroll as u64).min(100) as u32
        }
    }
}

/// Extracts only the visible `[scroll_y .. scroll_y + vp_h)` viewport slice from a tall
/// stitched BGRA8 buffer (up to `MAX_STITCH_HEIGHT`) and applies any intersecting mosaic
/// annotations to that slice so GPU bitmap memory stays strictly bounded to viewport size.
pub fn extract_stitched_viewport_slice(
    src_bgra: &[u8],
    img_w: u32,
    img_h: u32,
    scroll_y: i32,
    vp_w: u32,
    vp_h: u32,
    items: &[Annotation],
) -> Vec<u8> {
    let iw = img_w as usize;
    let ih = img_h as usize;
    let vw = (vp_w as usize).min(iw);
    let vh = (vp_h as usize).min(ih);
    if iw == 0 || ih == 0 || vw == 0 || vh == 0 {
        return Vec::new();
    }
    let Some(src_expected) = iw.checked_mul(ih).and_then(|n| n.checked_mul(4)) else {
        return Vec::new();
    };
    if src_bgra.len() < src_expected {
        return Vec::new();
    }

    let max_sy = ih.saturating_sub(vh);
    let sy = (scroll_y.max(0) as usize).min(max_sy);
    let src_stride = iw * 4;
    let dst_stride = vw * 4;
    let expected = dst_stride * vh;
    let mut slice = if vw == iw {
        let start = sy * src_stride;
        src_bgra[start..start + expected].to_vec()
    } else {
        let mut buf = vec![0u8; expected];
        for row in 0..vh {
            let src_off = (sy + row) * src_stride;
            let dst_off = row * dst_stride;
            buf[dst_off..dst_off + dst_stride]
                .copy_from_slice(&src_bgra[src_off..src_off + dst_stride]);
        }
        buf
    };

    let cur_bounds =
        crate::compositor::mosaic_annotations_bounds(vw as u32, vh as u32, (0, sy as i32), items);
    if let Some(bounds) = cur_bounds {
        if vw == iw {
            let start = sy * src_stride;
            let base_slice = &src_bgra[start..start + expected];
            crate::compositor::update_mosaic_annotations_region(
                base_slice,
                &mut slice,
                vw as u32,
                vh as u32,
                (0, sy as i32),
                items,
                bounds,
            );
        } else {
            let base = slice.clone();
            crate::compositor::update_mosaic_annotations_region(
                &base,
                &mut slice,
                vw as u32,
                vh as u32,
                (0, sy as i32),
                items,
                bounds,
            );
        }
    }
    slice
}

/// Pure cross-platform screenshot overlay interaction state machine.
#[derive(Debug, Clone)]
pub struct OverlayInteractionState {
    pub config: ScreenshotConfig,
    pub language: UiLanguage,
    pub monitor_bounds: Vec<RectI32>,
    pub state: ScreenshotSessionState,
    pub active_monitor: usize,
    pub cursor_virtual: (i32, i32),
    pub hovered_snap_rect: Option<RectI32>,
    pub selection: Option<SelectionBox>,
    pub stitched_review: Option<StitchedReviewState>,
    pub tool: ScreenshotTool,
    pub style: AnnotationStyle,
    pub arrow_style: ArrowStyle,
    pub mosaic_mode: MosaicMode,
    pub mosaic_shape_mode: MosaicShapeMode,
    pub color_format: ColorCopyFormat,
    pub doc: AnnotationDocument,
    pub doc_revision: u64,
    pub mosaic_revision: u64,
    pub drag: DragMode,
    pub text_edit: Option<InlineTextEditor>,
    pub hovered_toolbar_idx: Option<usize>,
    pub beautify_enabled: bool,
    pub beautify_preset: BeautifyPreset,
    pub privacy_auto_ran: bool,
    pub status_toast: Option<String>,
    last_click_annotation: Option<PendingClickAnnotation>,
}

impl OverlayInteractionState {
    pub fn new(
        monitor_bounds: Vec<RectI32>,
        active_monitor: usize,
        cursor_virtual: (i32, i32),
        config: ScreenshotConfig,
        language: UiLanguage,
    ) -> Self {
        let default_color = Rgba::from_hex(&config.default_color_hex).unwrap_or(WECHAT_PALETTE[0]);
        let init_style = AnnotationStyle {
            color: default_color,
            stroke_width: config.default_stroke_width.clamp(1.0, 24.0),
            ..Default::default()
        };
        let beautify_enabled = config.beautify_default;
        Self {
            config,
            language,
            monitor_bounds,
            state: ScreenshotSessionState::Selecting,
            active_monitor,
            cursor_virtual,
            hovered_snap_rect: None,
            selection: None,
            stitched_review: None,
            tool: ScreenshotTool::Select,
            style: init_style,
            arrow_style: ArrowStyle::WeChatTapered,
            mosaic_mode: MosaicMode::Pixelate,
            mosaic_shape_mode: MosaicShapeMode::Rect,
            color_format: ColorCopyFormat::Hex,
            doc: AnnotationDocument::new(),
            doc_revision: 1,
            mosaic_revision: 1,
            drag: DragMode::None,
            text_edit: None,
            hovered_toolbar_idx: None,
            beautify_enabled,
            beautify_preset: BeautifyPreset::Sunset,
            privacy_auto_ran: false,
            status_toast: None,
            last_click_annotation: None,
        }
    }

    pub fn is_stitched_review(&self) -> bool {
        self.stitched_review.is_some()
    }

    /// Maps a virtual-screen pointer position `(vx, vy)` into annotation document coordinates.
    /// In normal mode this is identity; in stitched review mode it maps into stitched image
    /// coordinates `(0..image_width, 0..image_height)` accounting for `scroll_y`.
    pub fn virtual_to_doc_point(&self, vx: i32, vy: i32) -> PointF32 {
        if let Some(sr) = self.stitched_review {
            PointF32::new(
                (vx - sr.viewport_rect.x) as f32,
                (vy - sr.viewport_rect.y + sr.scroll_y) as f32,
            )
        } else {
            PointF32::new(vx as f32, vy as f32)
        }
    }

    /// Maps an annotation document point back to virtual-screen coordinates.
    pub fn doc_to_virtual_point(&self, pt: PointF32) -> PointF32 {
        if let Some(sr) = self.stitched_review {
            PointF32::new(
                pt.x + sr.viewport_rect.x as f32,
                pt.y - sr.scroll_y as f32 + sr.viewport_rect.y as f32,
            )
        } else {
            pt
        }
    }

    /// Transitions the overlay into the scrollable post-stitch review & annotation state
    /// after `ScrollCaptureOutcome::Completed`.
    pub fn enter_stitched_review(
        &mut self,
        origin_selection: RectI32,
        width: u32,
        height: u32,
        frames_merged: usize,
        was_hdr_tonemapped: bool,
    ) -> OverlayCommand {
        let mon_bounds = self
            .monitor_bounds
            .get(self.active_monitor)
            .copied()
            .unwrap_or(origin_selection);
        let viewport_rect = StitchedReviewState::compute_viewport_rect(mon_bounds, width, height);
        self.state = ScreenshotSessionState::Annotating;
        self.selection = Some(SelectionBox {
            rect: viewport_rect,
        });
        self.stitched_review = Some(StitchedReviewState {
            origin_selection,
            image_width: width,
            image_height: height,
            viewport_rect,
            scroll_y: 0,
            frames_merged,
            was_hdr_tonemapped,
        });
        self.doc = AnnotationDocument::new();
        self.doc_revision += 1;
        self.mosaic_revision += 1;
        self.drag = DragMode::None;
        self.text_edit = None;
        self.tool = ScreenshotTool::Select;
        self.hovered_snap_rect = None;
        self.privacy_auto_ran = false;
        self.last_click_annotation = None;

        let msg = match self.language {
            UiLanguage::Zh => {
                format!("已拼接 {frames_merged} 帧（{width}×{height}），滚轮可浏览并标注")
            }
            UiLanguage::En => {
                format!("Stitched {frames_merged} frames ({width}×{height}) — scroll to review")
            }
        };
        self.set_toast(msg)
    }

    /// Handles vertical mouse wheel scrolling while in stitched review mode.
    pub fn on_mouse_wheel(&mut self, delta: i16) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        if let Some(sr) = &mut self.stitched_review {
            let step = (-(delta as i32) * 90) / 120;
            let step = if step == 0 && delta != 0 {
                if delta > 0 { -45 } else { 45 }
            } else {
                step
            };
            if sr.scroll_by(step) {
                cmd.invalidate(InvalidationScope::ActiveOnly);
                if self.text_edit.is_some() {
                    cmd.update_ime = true;
                }
            }
        }
        cmd
    }

    pub fn toolbar_dimensions(&self) -> (i32, i32) {
        let count = TOOLBAR_ITEMS.len() as i32;
        let w = TOOLBAR_PAD_X * 2 + count * TOOLBAR_BTN_W + (count - 1) * TOOLBAR_GAP;
        let h = TOOLBAR_PAD_Y * 2 + TOOLBAR_BTN_H;
        (w, h)
    }

    pub fn has_subbar(&self) -> bool {
        self.tool != ScreenshotTool::Select || self.doc.selected_id().is_some()
    }

    /// Returns the effective tool context driving the contextual style subbar:
    /// the active drawing tool when drawing, or the selected annotation's kind in Select mode.
    pub fn subbar_context_tool(&self) -> ScreenshotTool {
        if self.tool != ScreenshotTool::Select {
            return self.tool;
        }
        let Some(sel_id) = self.doc.selected_id() else {
            return ScreenshotTool::Select;
        };
        let Some(item) = self.doc.get(sel_id) else {
            return ScreenshotTool::Select;
        };
        match item.kind {
            AnnotationKind::Rect { .. } => ScreenshotTool::Rect,
            AnnotationKind::Ellipse { .. } => ScreenshotTool::Ellipse,
            AnnotationKind::Arrow { .. } => ScreenshotTool::Arrow,
            AnnotationKind::Line { .. } => ScreenshotTool::Line,
            AnnotationKind::Freehand(_) => ScreenshotTool::Freehand,
            AnnotationKind::Highlighter(_) => ScreenshotTool::Highlighter,
            AnnotationKind::Text { .. } => ScreenshotTool::Text,
            AnnotationKind::Mosaic { .. } => ScreenshotTool::Mosaic,
            AnnotationKind::StepBadge { .. } => ScreenshotTool::StepBadge,
        }
    }

    /// Returns the style currently displayed in the contextual subbar.
    pub fn subbar_display_style(&self) -> AnnotationStyle {
        if let Some(te) = &self.text_edit {
            return te.style.clone();
        }
        if let Some(sel_id) = self.doc.selected_id()
            && let Some(item) = self.doc.get(sel_id)
        {
            return item.style.clone();
        }
        self.style.clone()
    }

    /// Computes right-side contextual toggle pills (geometry, bilingual label, and active state)
    /// shared between `handle_subbar_click` and the Win32 Direct2D subbar renderer.
    pub fn subbar_pills(&self, sub: RectI32) -> Vec<SubbarPill> {
        let ctx_tool = self.subbar_context_tool();
        let style = self.subbar_display_style();
        let lang = self.language;
        let slot0 = RectI32::new(sub.right() - 96, sub.y + 5, 88, sub.height - 10);
        let slot1 = RectI32::new(sub.right() - 174, sub.y + 5, 72, sub.height - 10);
        let slot2 = RectI32::new(sub.right() - 252, sub.y + 5, 72, sub.height - 10);
        let mut pills = Vec::with_capacity(3);
        match ctx_tool {
            ScreenshotTool::Rect => {
                pills.push(SubbarPill {
                    kind: SubbarPillKind::Filled,
                    rect: slot0,
                    label: overlay_subbar_label(
                        lang,
                        if style.filled { "filled" } else { "hollow" },
                    ),
                    active: style.filled,
                });
                pills.push(SubbarPill {
                    kind: SubbarPillKind::Dashed,
                    rect: slot1,
                    label: overlay_subbar_label(
                        lang,
                        if style.dashed { "dashed" } else { "solid" },
                    ),
                    active: style.dashed,
                });
                pills.push(SubbarPill {
                    kind: SubbarPillKind::CornerRadius,
                    rect: slot2,
                    label: overlay_subbar_label(
                        lang,
                        if style.corner_radius > 0.5 {
                            "rounded"
                        } else {
                            "sharp"
                        },
                    ),
                    active: style.corner_radius > 0.5,
                });
            }
            ScreenshotTool::Ellipse => {
                pills.push(SubbarPill {
                    kind: SubbarPillKind::Filled,
                    rect: slot0,
                    label: overlay_subbar_label(
                        lang,
                        if style.filled { "filled" } else { "hollow" },
                    ),
                    active: style.filled,
                });
                pills.push(SubbarPill {
                    kind: SubbarPillKind::Dashed,
                    rect: slot1,
                    label: overlay_subbar_label(
                        lang,
                        if style.dashed { "dashed" } else { "solid" },
                    ),
                    active: style.dashed,
                });
            }
            ScreenshotTool::Line => {
                pills.push(SubbarPill {
                    kind: SubbarPillKind::Dashed,
                    rect: slot0,
                    label: overlay_subbar_label(
                        lang,
                        if style.dashed { "dashed" } else { "solid" },
                    ),
                    active: style.dashed,
                });
            }
            ScreenshotTool::Mosaic => {
                pills.push(SubbarPill {
                    kind: SubbarPillKind::MosaicMode,
                    rect: slot0,
                    label: overlay_subbar_label(
                        lang,
                        match self.mosaic_mode {
                            MosaicMode::Pixelate => "pixelate",
                            MosaicMode::GaussianBlur => "blur",
                        },
                    ),
                    active: self.mosaic_mode == MosaicMode::GaussianBlur,
                });
                if self.tool == ScreenshotTool::Mosaic {
                    pills.push(SubbarPill {
                        kind: SubbarPillKind::MosaicShape,
                        rect: slot1,
                        label: overlay_subbar_label(
                            lang,
                            match self.mosaic_shape_mode {
                                MosaicShapeMode::Rect => "mosaic_rect",
                                MosaicShapeMode::Brush => "mosaic_brush",
                            },
                        ),
                        active: self.mosaic_shape_mode == MosaicShapeMode::Brush,
                    });
                }
            }
            ScreenshotTool::Text => {
                pills.push(SubbarPill {
                    kind: SubbarPillKind::TextBgPill,
                    rect: slot0,
                    label: overlay_subbar_label(
                        lang,
                        if style.text_bg_pill {
                            "text_pill_on"
                        } else {
                            "text_pill_off"
                        },
                    ),
                    active: style.text_bg_pill,
                });
            }
            ScreenshotTool::Arrow => {
                pills.push(SubbarPill {
                    kind: SubbarPillKind::ArrowStyle,
                    rect: slot0,
                    label: overlay_subbar_label(
                        lang,
                        match self.arrow_style {
                            ArrowStyle::WeChatTapered => "arrow_tapered",
                            ArrowStyle::Classic => "arrow_classic",
                            ArrowStyle::Double => "arrow_double",
                        },
                    ),
                    active: false,
                });
            }
            _ => {}
        }
        pills
    }

    fn apply_style_to_selected(&mut self, mutate: impl FnOnce(&mut AnnotationStyle)) {
        let Some(sel_id) = self.doc.selected_id() else {
            return;
        };
        let Some(item) = self.doc.get(sel_id) else {
            return;
        };
        let is_mosaic = matches!(item.kind, AnnotationKind::Mosaic { .. });
        let mut next = item.style.clone();
        mutate(&mut next);
        if self.doc.update_style(sel_id, next) {
            self.doc_revision += 1;
            if is_mosaic {
                self.mosaic_revision += 1;
            }
        }
    }

    pub fn compute_toolbar_rects(&self, mon_idx: usize) -> Option<(RectI32, Option<RectI32>)> {
        if self.state != ScreenshotSessionState::Annotating || mon_idx != self.active_monitor {
            return None;
        }
        let sel = self.selection?;
        let mon = self.monitor_bounds.get(mon_idx)?;
        let (tw, th) = self.toolbar_dimensions();
        let total_h = if self.has_subbar() {
            th + 6 + SUBBAR_H
        } else {
            th
        };
        let combined = sel.place_toolbar(tw, total_h, 8, *mon);
        let main_bar = RectI32::new(combined.x, combined.y, tw, th);
        let sub_bar = if self.has_subbar() {
            Some(RectI32::new(combined.x, combined.y + th + 6, tw, SUBBAR_H))
        } else {
            None
        };
        Some((main_bar, sub_bar))
    }

    pub fn hit_test_toolbar(&self, mon_idx: usize, vx: i32, vy: i32) -> Option<usize> {
        let (main_bar, _) = self.compute_toolbar_rects(mon_idx)?;
        if !main_bar.contains(vx, vy) {
            return None;
        }
        for i in 0..TOOLBAR_ITEMS.len() {
            let bx = main_bar.x + TOOLBAR_PAD_X + (i as i32) * (TOOLBAR_BTN_W + TOOLBAR_GAP);
            let by = main_bar.y + TOOLBAR_PAD_Y;
            if RectI32::new(bx, by, TOOLBAR_BTN_W, TOOLBAR_BTN_H).contains(vx, vy) {
                return Some(i);
            }
        }
        None
    }

    pub fn hits_toolbar(&self, mon_idx: usize, vx: i32, vy: i32) -> bool {
        self.compute_toolbar_rects(mon_idx)
            .is_some_and(|(main_bar, _)| main_bar.contains(vx, vy))
    }

    pub fn hits_subbar(&self, mon_idx: usize, vx: i32, vy: i32) -> bool {
        self.compute_toolbar_rects(mon_idx)
            .and_then(|(_, sub)| sub)
            .is_some_and(|sub| sub.contains(vx, vy))
    }

    fn rect_contains_inclusive(rect: RectI32, px: i32, py: i32) -> bool {
        px >= rect.x && px <= rect.right() && py >= rect.y && py <= rect.bottom()
    }

    pub fn remember_current_tool_style(&mut self) {
        if self.tool == ScreenshotTool::Select {
            return;
        }
        self.config.tool_styles.insert(
            self.tool.key_name().to_string(),
            ToolStylePreset {
                color_hex: self.style.color.to_hex(),
                stroke_width: self.style.stroke_width,
            },
        );
    }

    pub fn restore_tool_style(&mut self, tool: ScreenshotTool) {
        if let Some(preset) = self.config.tool_styles.get(tool.key_name()) {
            if let Some(col) = Rgba::from_hex(&preset.color_hex) {
                self.style.color = col;
            }
            self.style.stroke_width = preset.stroke_width.clamp(1.0, 24.0);
        }
        if tool == ScreenshotTool::Text {
            self.style.font_size = match self.style.stroke_width.round() as i32 {
                ..=2 => 15.0,
                3..=4 => 20.0,
                _ => 28.0,
            };
        }
    }

    pub fn handle_subbar_click(&mut self, mon_idx: usize, vx: i32, vy: i32) -> bool {
        let Some((_, Some(sub))) = self.compute_toolbar_rects(mon_idx) else {
            return false;
        };
        if !sub.contains(vx, vy) {
            return false;
        }
        self.last_click_annotation = None;
        let ctx_tool = self.subbar_context_tool();
        // 3 stroke width dots
        let mut cx = sub.x + 12;
        let cy = sub.y + sub.height / 2;
        for &w in &STROKE_PRESETS {
            if (vx - (cx + 10)).abs() <= 12 && (vy - cy).abs() <= 12 {
                self.style.stroke_width = w;
                let mapped_font_size = match w.round() as i32 {
                    ..=2 => 15.0,
                    3..=4 => 20.0,
                    _ => 28.0,
                };
                if ctx_tool == ScreenshotTool::Text {
                    self.style.font_size = mapped_font_size;
                    if let Some(te) = &mut self.text_edit {
                        te.style.stroke_width = w;
                        te.style.font_size = mapped_font_size;
                    }
                    self.apply_style_to_selected(|s| {
                        s.stroke_width = w;
                        s.font_size = mapped_font_size;
                    });
                } else {
                    self.apply_style_to_selected(|s| {
                        s.stroke_width = w;
                    });
                }
                self.remember_current_tool_style();
                return true;
            }
            cx += 26;
        }

        // 8 WeChat palette color swatches
        cx += 10;
        for &col in &WECHAT_PALETTE {
            if (vx - (cx + 10)).abs() <= 11 && (vy - cy).abs() <= 11 {
                self.style.color = col;
                self.remember_current_tool_style();
                if let Some(te) = &mut self.text_edit {
                    te.style.color = col;
                }
                if let Some(sel_id) = self.doc.selected_id()
                    && self.doc.recolor(sel_id, col)
                {
                    self.doc_revision += 1;
                }
                return true;
            }
            cx += 24;
        }

        // Right-side contextual toggle pills
        let pills = self.subbar_pills(sub);
        for pill in pills {
            if pill.rect.contains(vx, vy) {
                match pill.kind {
                    SubbarPillKind::Filled => {
                        let next = !self.subbar_display_style().filled;
                        self.style.filled = next;
                        self.apply_style_to_selected(|s| s.filled = next);
                    }
                    SubbarPillKind::Dashed => {
                        let next = !self.subbar_display_style().dashed;
                        self.style.dashed = next;
                        self.apply_style_to_selected(|s| s.dashed = next);
                    }
                    SubbarPillKind::CornerRadius => {
                        let next = if self.subbar_display_style().corner_radius > 0.5 {
                            0.0
                        } else {
                            ROUNDED_CORNER_RADIUS
                        };
                        self.style.corner_radius = next;
                        self.apply_style_to_selected(|s| s.corner_radius = next);
                    }
                    SubbarPillKind::MosaicMode => {
                        self.mosaic_mode = match self.mosaic_mode {
                            MosaicMode::Pixelate => MosaicMode::GaussianBlur,
                            MosaicMode::GaussianBlur => MosaicMode::Pixelate,
                        };
                    }
                    SubbarPillKind::MosaicShape => {
                        self.mosaic_shape_mode = match self.mosaic_shape_mode {
                            MosaicShapeMode::Rect => MosaicShapeMode::Brush,
                            MosaicShapeMode::Brush => MosaicShapeMode::Rect,
                        };
                    }
                    SubbarPillKind::TextBgPill => {
                        let next = !self.subbar_display_style().text_bg_pill;
                        self.style.text_bg_pill = next;
                        if let Some(te) = &mut self.text_edit {
                            te.style.text_bg_pill = next;
                        }
                        self.apply_style_to_selected(|s| s.text_bg_pill = next);
                    }
                    SubbarPillKind::ArrowStyle => {
                        self.arrow_style = match self.arrow_style {
                            ArrowStyle::WeChatTapered => ArrowStyle::Classic,
                            ArrowStyle::Classic => ArrowStyle::Double,
                            ArrowStyle::Double => ArrowStyle::WeChatTapered,
                        };
                    }
                }
                return true;
            }
        }
        true
    }

    pub fn commit_text_edit(&mut self) {
        self.last_click_annotation = None;
        if let Some(te) = self.text_edit.take() {
            let full = te.combined_text();
            if let Some(edit_id) = te.editing_id {
                if full.trim().is_empty() {
                    if self.doc.remove(edit_id) {
                        self.doc_revision += 1;
                    }
                } else {
                    let text_changed = self.doc.update_text(edit_id, full);
                    let style_changed = self.doc.update_style(edit_id, te.style);
                    if text_changed || style_changed {
                        self.doc_revision += 1;
                    }
                }
            } else if !full.trim().is_empty() {
                self.doc.add(
                    AnnotationKind::Text {
                        pos: te.pos,
                        content: full,
                    },
                    te.style,
                );
                self.doc_revision += 1;
            }
        }
    }

    pub fn shape_rect(a: PointF32, b: PointF32, square: bool) -> RectI32 {
        let mut dx = b.x - a.x;
        let mut dy = b.y - a.y;
        if square {
            let side = dx.abs().max(dy.abs());
            dx = if dx < 0.0 { -side } else { side };
            dy = if dy < 0.0 { -side } else { side };
        }
        RectI32::from_corners(
            a.x.round() as i32,
            a.y.round() as i32,
            (a.x + dx).round() as i32,
            (a.y + dy).round() as i32,
        )
    }

    pub fn rect_mostly_covered(candidate: RectI32, existing: RectI32) -> bool {
        let area = (candidate.width.max(0) as i64) * (candidate.height.max(0) as i64);
        if area <= 0 {
            return true;
        }
        let ix0 = candidate.x.max(existing.x);
        let iy0 = candidate.y.max(existing.y);
        let ix1 = candidate.right().min(existing.right());
        let iy1 = candidate.bottom().min(existing.bottom());
        if ix1 <= ix0 || iy1 <= iy0 {
            return false;
        }
        let inter = ((ix1 - ix0) as i64) * ((iy1 - iy0) as i64);
        inter * 4 >= area * 3
    }

    pub fn build_preview_annotation(&self, shift: bool) -> Option<Annotation> {
        let DragMode::Drawing {
            tool,
            start,
            current,
            points,
        } = &self.drag
        else {
            return None;
        };
        let kind = match tool {
            ScreenshotTool::Rect => {
                let r = Self::shape_rect(*start, *current, shift);
                AnnotationKind::Rect { rect: r }
            }
            ScreenshotTool::Ellipse => {
                let r = Self::shape_rect(*start, *current, shift);
                AnnotationKind::Ellipse { rect: r }
            }
            ScreenshotTool::Line => {
                let end = if shift {
                    snap_angle_15deg(*start, *current)
                } else {
                    *current
                };
                AnnotationKind::Line { start: *start, end }
            }
            ScreenshotTool::Arrow => {
                let end = if shift {
                    snap_angle_15deg(*start, *current)
                } else {
                    *current
                };
                AnnotationKind::Arrow {
                    start: *start,
                    end,
                    style: self.arrow_style,
                }
            }
            ScreenshotTool::Freehand => AnnotationKind::Freehand(points.clone()),
            ScreenshotTool::Highlighter => AnnotationKind::Highlighter(points.clone()),
            ScreenshotTool::Mosaic => {
                let shape = match self.mosaic_shape_mode {
                    MosaicShapeMode::Rect => {
                        MosaicShape::Rect(Self::shape_rect(*start, *current, false))
                    }
                    MosaicShapeMode::Brush => MosaicShape::Brush(points.clone()),
                };
                AnnotationKind::Mosaic {
                    mode: self.mosaic_mode,
                    shape,
                    intensity: (self.style.stroke_width * 3.0).clamp(8.0, 28.0),
                }
            }
            ScreenshotTool::StepBadge => {
                let tail = if start.distance_to(*current) >= 16.0 {
                    Some(*current)
                } else {
                    None
                };
                AnnotationKind::StepBadge {
                    center: *start,
                    number: self.doc.next_step_number(),
                    tail,
                }
            }
            ScreenshotTool::Select | ScreenshotTool::Text => return None,
        };
        Some(Annotation {
            id: 0,
            kind,
            style: self.style.clone(),
        })
    }

    pub fn set_toast(&mut self, msg: impl Into<String>) -> OverlayCommand {
        self.status_toast = Some(msg.into());
        OverlayCommand {
            arm_toast_timer: true,
            invalidation: InvalidationScope::ActiveOnly,
            ..Default::default()
        }
    }

    pub fn on_toast_timer(&mut self) -> OverlayCommand {
        if self.status_toast.take().is_some() {
            OverlayCommand {
                invalidation: InvalidationScope::ActiveOnly,
                ..Default::default()
            }
        } else {
            OverlayCommand::default()
        }
    }

    pub fn toggle_beautify(&mut self, cycle_preset: bool) -> OverlayCommand {
        if cycle_preset {
            self.beautify_preset = self.beautify_preset.next();
            self.beautify_enabled = true;
        } else {
            self.beautify_enabled = !self.beautify_enabled;
        }
        let msg = if self.beautify_enabled {
            match self.language {
                UiLanguage::Zh => format!(
                    "美化套壳已开启：{}（Shift+B 切换风格）",
                    self.beautify_preset.label_zh()
                ),
                UiLanguage::En => format!(
                    "Beautify ON: {} (Shift+B cycles)",
                    self.beautify_preset.label_en()
                ),
            }
        } else {
            match self.language {
                UiLanguage::Zh => "美化套壳已关闭".to_string(),
                UiLanguage::En => "Beautify OFF".to_string(),
            }
        };
        self.set_toast(msg)
    }

    /// Deduplicates detected privacy redaction candidates against existing mosaic rectangles
    /// (skipping any candidate at least 75% covered by an existing mosaic), commits the new
    /// batch to `self.doc`, and sets a localized status toast.
    pub fn apply_privacy_redactions(
        &mut self,
        candidates: Vec<AnnotationKind>,
    ) -> (usize, OverlayCommand) {
        let existing_mosaics: Vec<RectI32> = self
            .doc
            .items()
            .iter()
            .filter_map(|a| match a.kind {
                AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(r),
                    ..
                } => Some(r),
                _ => None,
            })
            .collect();

        let style = self.style.clone();
        let batch: Vec<(AnnotationKind, AnnotationStyle)> = candidates
            .into_iter()
            .filter(|kind| match kind {
                AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(r),
                    ..
                } => !existing_mosaics
                    .iter()
                    .any(|ex| Self::rect_mostly_covered(*r, *ex)),
                _ => true,
            })
            .map(|kind| (kind, style.clone()))
            .collect();

        let count = batch.len();
        self.last_click_annotation = None;
        let cmd = if count > 0 {
            self.doc.add_batch(batch);
            self.doc_revision += 1;
            self.mosaic_revision += 1;
            let msg = match self.language {
                UiLanguage::Zh => format!("已自动打码 {count} 处敏感信息（Ctrl+Z 一键撤销）"),
                UiLanguage::En => format!("Redacted {count} sensitive item(s) (Ctrl+Z to undo)"),
            };
            self.set_toast(msg)
        } else {
            let msg = match self.language {
                UiLanguage::Zh => "未检测到新的手机号 / 邮箱 / IP / 密钥",
                UiLanguage::En => "No new phone / email / IP / API key detected",
            };
            self.set_toast(msg)
        };
        (count, cmd)
    }

    /// Returns a localized lightweight status toast while background OCR / privacy scanning runs.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub(crate) fn ocr_in_progress_toast(&self, kind: AsyncOcrKind) -> &'static str {
        match (kind, self.language) {
            (AsyncOcrKind::OcrAndQr, UiLanguage::Zh) => "正在识别文字与二维码...",
            (AsyncOcrKind::OcrAndQr, UiLanguage::En) => "Recognizing text & QR...",
            (AsyncOcrKind::PrivacyRedact, UiLanguage::Zh) => "正在识别敏感信息...",
            (AsyncOcrKind::PrivacyRedact, UiLanguage::En) => "Scanning sensitive info...",
        }
    }

    /// Applies a completed background OCR or privacy-redaction payload to the overlay state.
    #[cfg_attr(not(windows), allow(dead_code))]
    pub(crate) fn apply_async_ocr_payload(
        &mut self,
        payload: AsyncOcrPayload,
    ) -> AsyncOcrApplyOutcome {
        match payload {
            AsyncOcrPayload::OcrAndQr(ext) => {
                let combined = ext.combined_clipboard_text();
                if combined.trim().is_empty() {
                    let msg = match self.language {
                        UiLanguage::Zh => "未识别到文字或二维码",
                        UiLanguage::En => "No text or QR code detected",
                    };
                    let cmd = self.set_toast(msg);
                    AsyncOcrApplyOutcome::StayInOverlay {
                        cmd,
                        redacted_count: 0,
                    }
                } else {
                    self.state = ScreenshotSessionState::Completed;
                    AsyncOcrApplyOutcome::CompleteOcr {
                        text: combined,
                        qr_count: ext.qr_codes.len(),
                    }
                }
            }
            AsyncOcrPayload::PrivacyRedact { annotations } => {
                let (count, cmd) = self.apply_privacy_redactions(annotations);
                AsyncOcrApplyOutcome::StayInOverlay {
                    cmd,
                    redacted_count: count,
                }
            }
        }
    }

    pub fn execute_toolbar_action(&mut self, action: ToolbarAction, shift: bool) -> OverlayCommand {
        self.last_click_annotation = None;
        self.commit_text_edit();
        let mut cmd = OverlayCommand::default();
        match action {
            ToolbarAction::Tool(t) => {
                self.tool = if self.tool == t {
                    ScreenshotTool::Select
                } else {
                    self.restore_tool_style(t);
                    t
                };
                self.doc.set_selected(None);
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            ToolbarAction::Undo => {
                if self.doc.undo() {
                    self.doc_revision += 1;
                    self.mosaic_revision += 1;
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
            ToolbarAction::Redo => {
                if self.doc.redo() {
                    self.doc_revision += 1;
                    self.mosaic_revision += 1;
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
            ToolbarAction::Beautify => {
                return self.toggle_beautify(shift);
            }
            ToolbarAction::PrivacyRedact => {
                cmd.effect = Some(OverlayEffect::RunPrivacyRedact);
            }
            ToolbarAction::Ocr => {
                cmd.effect = Some(OverlayEffect::RunOcrAndQr);
            }
            ToolbarAction::ScrollCapture => {
                if !self.is_stitched_review()
                    && let Some(sel) = self.selection
                {
                    cmd.effect = Some(OverlayEffect::RunScrollCapture(sel.rect));
                }
            }
            ToolbarAction::Pin => {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: true,
                });
            }
            ToolbarAction::Save => {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: true,
                    save_as: false,
                    pin_mode: false,
                });
            }
            ToolbarAction::SaveAs => {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: true,
                    pin_mode: false,
                });
            }
            ToolbarAction::Cancel => {
                cmd.effect = Some(OverlayEffect::CancelSession);
            }
            ToolbarAction::Done => {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: false,
                });
            }
        }
        cmd
    }

    pub fn needs_snap_update(&self) -> bool {
        self.state == ScreenshotSessionState::Selecting && matches!(self.drag, DragMode::None)
    }

    pub fn on_capture_lost(&mut self) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        let finished_drag = std::mem::replace(&mut self.drag, DragMode::None);
        match finished_drag {
            DragMode::MovingAnnotation { before, .. }
            | DragMode::ResizingAnnotation { before, .. } => {
                let _ = self.doc.commit_modify(*before);
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::Drawing {
                tool: ScreenshotTool::Mosaic,
                ..
            } if self.mosaic_shape_mode == MosaicShapeMode::Brush => {
                self.mosaic_revision += 1;
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::None => {}
            _ => {
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
        }
        cmd
    }

    pub fn on_mouse_move(
        &mut self,
        mon_idx: usize,
        vx: i32,
        vy: i32,
        shift: bool,
        hovered_snap: Option<RectI32>,
    ) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        self.cursor_virtual = (vx, vy);

        if self.state == ScreenshotSessionState::Selecting && matches!(self.drag, DragMode::None) {
            let prev_monitor = self.active_monitor;
            self.active_monitor = mon_idx;
            self.hovered_snap_rect = hovered_snap;
            cmd.invalidate(if mon_idx != prev_monitor {
                InvalidationScope::Monitors(prev_monitor, mon_idx)
            } else {
                InvalidationScope::ActiveOnly
            });
            return cmd;
        }

        let new_hover = self.hit_test_toolbar(mon_idx, vx, vy);
        if new_hover != self.hovered_toolbar_idx {
            self.hovered_toolbar_idx = new_hover;
            cmd.invalidate(InvalidationScope::ActiveOnly);
        }
        let Some(active_mon_bounds) = self.monitor_bounds.get(self.active_monitor).copied() else {
            return cmd;
        };
        let doc_pt = self.virtual_to_doc_point(vx, vy);
        match &mut self.drag {
            DragMode::None => {}
            DragMode::SelectingNew { anchor, moved } => {
                if (vx - anchor.0).abs() >= 4 || (vy - anchor.1).abs() >= 4 {
                    *moved = true;
                }
                let lock = if shift {
                    AspectLock::Square1x1
                } else {
                    AspectLock::Free
                };
                self.selection = Some(SelectionBox::from_drag(
                    *anchor,
                    (vx, vy),
                    lock,
                    active_mon_bounds,
                ));
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::ResizingSelection { handle, last_pt } => {
                let dx = vx - last_pt.0;
                let dy = vy - last_pt.1;
                *last_pt = (vx, vy);
                let h = *handle;
                let lock = if shift {
                    AspectLock::Square1x1
                } else {
                    AspectLock::Free
                };
                if let Some(sel) = &mut self.selection {
                    sel.resize_edge(h, dx, dy, lock, active_mon_bounds);
                }
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::MovingAnnotation { before, last_pt } => {
                let dx = doc_pt.x - last_pt.x;
                let dy = doc_pt.y - last_pt.y;
                *last_pt = doc_pt;
                let target_id = before.id;
                let is_mosaic = matches!(before.kind, AnnotationKind::Mosaic { .. });
                if self.doc.translate_live(target_id, dx, dy) {
                    self.doc_revision += 1;
                    if is_mosaic {
                        self.mosaic_revision += 1;
                    }
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
            DragMode::ResizingAnnotation {
                before,
                handle,
                anchor,
            } => {
                let target = doc_pt;
                let target_id = before.id;
                let is_mosaic = matches!(before.kind, AnnotationKind::Mosaic { .. });
                if self
                    .doc
                    .resize_handle_live(target_id, *handle, *anchor, target, shift)
                {
                    self.doc_revision += 1;
                    if is_mosaic {
                        self.mosaic_revision += 1;
                    }
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
            DragMode::Drawing {
                tool,
                current,
                points,
                ..
            } => {
                let pt = doc_pt;
                *current = pt;
                let is_mosaic_brush = *tool == ScreenshotTool::Mosaic
                    && self.mosaic_shape_mode == MosaicShapeMode::Brush;
                if (matches!(tool, ScreenshotTool::Freehand | ScreenshotTool::Highlighter)
                    || is_mosaic_brush)
                    && points.last().is_none_or(|prev| prev.distance_to(pt) >= 2.0)
                {
                    points.push(pt);
                    if is_mosaic_brush {
                        self.mosaic_revision += 1;
                    }
                }
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::PanningStitched { last_y } => {
                let dy = *last_y - vy;
                *last_y = vy;
                if let Some(sr) = &mut self.stitched_review
                    && sr.scroll_by(dy)
                {
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
        }
        cmd
    }

    pub fn on_lbutton_down(
        &mut self,
        mon_idx: usize,
        vx: i32,
        vy: i32,
        shift: bool,
    ) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        self.cursor_virtual = (vx, vy);
        self.last_click_annotation = None;

        if self.state == ScreenshotSessionState::Selecting {
            let prev_monitor = self.active_monitor;
            self.active_monitor = mon_idx;
            self.drag = DragMode::SelectingNew {
                anchor: (vx, vy),
                moved: false,
            };
            cmd.set_capture = true;
            cmd.invalidate(if mon_idx != prev_monitor {
                InvalidationScope::Monitors(prev_monitor, mon_idx)
            } else {
                InvalidationScope::ActiveOnly
            });
        } else if self.state == ScreenshotSessionState::Annotating {
            if let Some(btn_idx) = self.hit_test_toolbar(mon_idx, vx, vy) {
                let action = TOOLBAR_ITEMS[btn_idx].0;
                return self.execute_toolbar_action(action, shift);
            } else if self.handle_subbar_click(mon_idx, vx, vy) {
                if self.text_edit.is_some() {
                    cmd.update_ime = true;
                }
                cmd.invalidate(InvalidationScope::ActiveOnly);
            } else if mon_idx == self.active_monitor {
                if self.tool == ScreenshotTool::Text {
                    self.commit_text_edit();
                    if self.selection.is_some_and(|s| s.rect.contains(vx, vy)) {
                        let doc_pt = self.virtual_to_doc_point(vx, vy);
                        self.text_edit = Some(InlineTextEditor::new(doc_pt, self.style.clone()));
                        cmd.update_ime = true;
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                } else if self.tool != ScreenshotTool::Select {
                    self.commit_text_edit();
                    if self.selection.is_some_and(|s| s.rect.contains(vx, vy)) {
                        self.status_toast = None;
                        let pt = self.virtual_to_doc_point(vx, vy);
                        if self.tool == ScreenshotTool::Mosaic
                            && self.mosaic_shape_mode == MosaicShapeMode::Brush
                        {
                            self.mosaic_revision += 1;
                        }
                        self.drag = DragMode::Drawing {
                            tool: self.tool,
                            start: pt,
                            current: pt,
                            points: vec![pt],
                        };
                        cmd.set_capture = true;
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                } else if let Some(sel) = self.selection {
                    if self.text_edit.is_some() {
                        self.commit_text_edit();
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                    // Select tool: check selected annotation resize/endpoint handles first,
                    // then hit-test annotations, then pan (stitched) or selection handles/body.
                    let pt = self.virtual_to_doc_point(vx, vy);
                    if let Some(sel_id) = self.doc.selected_id()
                        && let Some(before) = self.doc.get(sel_id).cloned()
                        && let Some(handle) = before.hit_test_handle(pt, 7.0)
                        && let Some(anchor) = before.handle_anchor(handle)
                    {
                        self.drag = DragMode::ResizingAnnotation {
                            before: Box::new(before),
                            handle,
                            anchor,
                        };
                        cmd.set_capture = true;
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    } else if let Some(hit_id) = self.doc.hit_test_top(pt, 6.0)
                        && let Some(before) = self.doc.get(hit_id).cloned()
                    {
                        self.doc.set_selected(Some(hit_id));
                        self.style = before.style.clone();
                        self.drag = DragMode::MovingAnnotation {
                            before: Box::new(before),
                            last_pt: pt,
                        };
                        cmd.set_capture = true;
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    } else if let Some(sr) = self.stitched_review {
                        self.doc.set_selected(None);
                        if sr.viewport_rect.contains(vx, vy) && sr.max_scroll_y() > 0 {
                            self.drag = DragMode::PanningStitched { last_y: vy };
                            cmd.set_capture = true;
                        }
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    } else {
                        self.doc.set_selected(None);
                        if let Some(handle) = sel.hit_test_handle(vx, vy, 8) {
                            self.drag = DragMode::ResizingSelection {
                                handle,
                                last_pt: (vx, vy),
                            };
                            cmd.set_capture = true;
                        }
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                }
            }
        }
        cmd
    }

    pub fn on_lbutton_up(&mut self, shift: bool) -> OverlayCommand {
        let mut cmd = OverlayCommand {
            release_capture: true,
            ..Default::default()
        };
        self.last_click_annotation = None;
        let finished_drag = std::mem::replace(&mut self.drag, DragMode::None);
        match finished_drag {
            DragMode::SelectingNew { moved, .. } => {
                if !moved && let Some(snap) = self.hovered_snap_rect {
                    self.selection = Some(SelectionBox { rect: snap });
                }
                if self
                    .selection
                    .is_some_and(|s| s.rect.width >= 4 && s.rect.height >= 4)
                {
                    self.state = ScreenshotSessionState::Annotating;
                    if self.config.privacy_auto_redact && !self.privacy_auto_ran {
                        self.privacy_auto_ran = true;
                        cmd.effect = Some(OverlayEffect::RunPrivacyRedact);
                    }
                } else {
                    self.selection = None;
                }
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::Drawing {
                tool,
                start,
                current,
                points,
            } => {
                match tool {
                    ScreenshotTool::StepBadge => {
                        let drag_dist = start.distance_to(current);
                        let tail = if drag_dist >= 16.0 {
                            Some(current)
                        } else {
                            None
                        };
                        let style = self.style.clone();
                        let id = self.doc.add_step_badge(start, tail, style);
                        self.doc_revision += 1;
                        if tail.is_none() && drag_dist < 4.0 {
                            self.last_click_annotation = Some(PendingClickAnnotation {
                                id,
                                doc_revision: self.doc_revision,
                                click_pos: (start.x.round() as i32, start.y.round() as i32),
                            });
                        }
                    }
                    ScreenshotTool::Rect => {
                        let r = Self::shape_rect(start, current, shift);
                        if r.width >= 3 && r.height >= 3 {
                            let style = self.style.clone();
                            self.doc.add(AnnotationKind::Rect { rect: r }, style);
                            self.doc_revision += 1;
                        }
                    }
                    ScreenshotTool::Ellipse => {
                        let r = Self::shape_rect(start, current, shift);
                        if r.width >= 3 && r.height >= 3 {
                            let style = self.style.clone();
                            self.doc.add(AnnotationKind::Ellipse { rect: r }, style);
                            self.doc_revision += 1;
                        }
                    }
                    ScreenshotTool::Line => {
                        let end = if shift {
                            snap_angle_15deg(start, current)
                        } else {
                            current
                        };
                        if start.distance_to(end) >= 3.0 {
                            let style = self.style.clone();
                            self.doc.add(AnnotationKind::Line { start, end }, style);
                            self.doc_revision += 1;
                        }
                    }
                    ScreenshotTool::Arrow => {
                        let end = if shift {
                            snap_angle_15deg(start, current)
                        } else {
                            current
                        };
                        if start.distance_to(end) >= 4.0 {
                            let style = self.style.clone();
                            let astyle = self.arrow_style;
                            self.doc.add(
                                AnnotationKind::Arrow {
                                    start,
                                    end,
                                    style: astyle,
                                },
                                style,
                            );
                            self.doc_revision += 1;
                        }
                    }
                    ScreenshotTool::Freehand => {
                        if !points.is_empty() {
                            let is_minimal_click = start.distance_to(current) < 4.0
                                && points.iter().all(|p| p.distance_to(start) < 4.0);
                            let style = self.style.clone();
                            let id = self.doc.add(AnnotationKind::Freehand(points), style);
                            self.doc_revision += 1;
                            if is_minimal_click {
                                self.last_click_annotation = Some(PendingClickAnnotation {
                                    id,
                                    doc_revision: self.doc_revision,
                                    click_pos: (start.x.round() as i32, start.y.round() as i32),
                                });
                            }
                        }
                    }
                    ScreenshotTool::Highlighter => {
                        if !points.is_empty() {
                            let is_minimal_click = start.distance_to(current) < 4.0
                                && points.iter().all(|p| p.distance_to(start) < 4.0);
                            let style = self.style.clone();
                            let id = self.doc.add(AnnotationKind::Highlighter(points), style);
                            self.doc_revision += 1;
                            if is_minimal_click {
                                self.last_click_annotation = Some(PendingClickAnnotation {
                                    id,
                                    doc_revision: self.doc_revision,
                                    click_pos: (start.x.round() as i32, start.y.round() as i32),
                                });
                            }
                        }
                    }
                    ScreenshotTool::Mosaic => {
                        let style = self.style.clone();
                        let mode = self.mosaic_mode;
                        let intensity = (style.stroke_width * 3.0).clamp(8.0, 28.0);
                        match self.mosaic_shape_mode {
                            MosaicShapeMode::Rect => {
                                let r = Self::shape_rect(start, current, false);
                                if r.width >= 4 && r.height >= 4 {
                                    self.doc.add(
                                        AnnotationKind::Mosaic {
                                            mode,
                                            shape: MosaicShape::Rect(r),
                                            intensity,
                                        },
                                        style,
                                    );
                                    self.doc_revision += 1;
                                    self.mosaic_revision += 1;
                                }
                            }
                            MosaicShapeMode::Brush => {
                                if !points.is_empty() {
                                    let is_minimal_click = start.distance_to(current) < 4.0
                                        && points.iter().all(|p| p.distance_to(start) < 4.0);
                                    let id = self.doc.add(
                                        AnnotationKind::Mosaic {
                                            mode,
                                            shape: MosaicShape::Brush(points),
                                            intensity,
                                        },
                                        style,
                                    );
                                    self.doc_revision += 1;
                                    self.mosaic_revision += 1;
                                    if is_minimal_click {
                                        self.last_click_annotation = Some(PendingClickAnnotation {
                                            id,
                                            doc_revision: self.doc_revision,
                                            click_pos: (
                                                start.x.round() as i32,
                                                start.y.round() as i32,
                                            ),
                                        });
                                    }
                                }
                            }
                        }
                    }
                    ScreenshotTool::Select | ScreenshotTool::Text => {}
                }
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::ResizingSelection { .. } | DragMode::PanningStitched { .. } => {
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::MovingAnnotation { before, .. }
            | DragMode::ResizingAnnotation { before, .. } => {
                let _ = self.doc.commit_modify(*before);
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            DragMode::None => {
                cmd.release_capture = false;
            }
        }
        cmd
    }

    pub fn on_lbutton_dblclk(&mut self, mon_idx: usize, vx: i32, vy: i32) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        if self.state != ScreenshotSessionState::Annotating
            || mon_idx != self.active_monitor
            || self.hits_toolbar(mon_idx, vx, vy)
            || self.hits_subbar(mon_idx, vx, vy)
            || !self
                .selection
                .is_some_and(|s| Self::rect_contains_inclusive(s.rect, vx, vy))
        {
            return cmd;
        }

        if let Some(te) = &self.text_edit {
            if !te.is_empty() {
                return cmd;
            }
            self.text_edit = None;
            cmd.update_ime = true;
        }

        // Double-clicking a placed text annotation reopens InlineTextEditor in place instead of
        // finishing the capture.
        let pt = self.virtual_to_doc_point(vx, vy);
        if let Some(hit_id) = self.doc.hit_test_top(pt, 6.0)
            && let Some(item) = self.doc.get(hit_id).cloned()
            && let AnnotationKind::Text { pos, content } = item.kind
        {
            if !matches!(self.drag, DragMode::None) {
                self.drag = DragMode::None;
                cmd.release_capture = true;
            }
            self.last_click_annotation = None;
            self.doc.set_selected(Some(hit_id));
            self.style = item.style.clone();
            self.text_edit = Some(InlineTextEditor::edit_existing(
                hit_id, pos, content, item.style,
            ));
            cmd.update_ime = true;
            cmd.invalidate(InvalidationScope::ActiveOnly);
            return cmd;
        }

        if let Some(pending) = self.last_click_annotation.take()
            && pending.doc_revision == self.doc_revision
            && (vx - pending.click_pos.0).abs() <= 8
            && (vy - pending.click_pos.1).abs() <= 8
            && self.doc.items().last().is_some_and(|a| a.id == pending.id)
            && self.doc.undo()
        {
            self.doc_revision += 1;
            self.mosaic_revision += 1;
        }

        if !matches!(self.drag, DragMode::None) {
            self.drag = DragMode::None;
            cmd.release_capture = true;
        }

        cmd.invalidate(InvalidationScope::ActiveOnly);
        cmd.effect = Some(OverlayEffect::FinishCapture {
            save_to_disk: false,
            save_as: false,
            pin_mode: false,
        });
        cmd
    }

    pub fn on_rbutton_up(&mut self) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        self.last_click_annotation = None;
        if self.text_edit.is_some() {
            self.commit_text_edit();
            cmd.invalidate(InvalidationScope::ActiveOnly);
        } else if self.is_stitched_review() {
            cmd.effect = Some(OverlayEffect::CancelSession);
        } else {
            let next = self.state.on_right_click();
            match next {
                ScreenshotSessionState::Selecting => {
                    self.state = ScreenshotSessionState::Selecting;
                    self.selection = None;
                    self.doc = AnnotationDocument::new();
                    self.doc_revision += 1;
                    self.mosaic_revision += 1;
                    self.tool = ScreenshotTool::Select;
                    self.privacy_auto_ran = false;
                    self.status_toast = None;
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
                ScreenshotSessionState::Cancelled => {
                    cmd.effect = Some(OverlayEffect::CancelSession);
                }
                _ => {}
            }
        }
        cmd
    }

    pub fn on_ime_composition(
        &mut self,
        result: Option<&str>,
        comp: Option<&str>,
    ) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        if let Some(te) = &mut self.text_edit
            && te.on_ime_composition(result, comp)
        {
            cmd.update_ime = true;
            cmd.invalidate(InvalidationScope::ActiveOnly);
        }
        cmd
    }

    pub fn on_ime_end(&mut self) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        if let Some(te) = &mut self.text_edit
            && te.on_ime_end()
        {
            cmd.invalidate(InvalidationScope::ActiveOnly);
        }
        cmd
    }

    pub fn on_char(&mut self, ch_u32: u32, ctrl: bool) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        let (changed, commit) = if let Some(te) = &mut self.text_edit {
            te.on_wm_char(ch_u32, ctrl)
        } else {
            (false, false)
        };
        if commit {
            self.commit_text_edit();
            cmd.invalidate(InvalidationScope::ActiveOnly);
        } else if changed {
            cmd.update_ime = true;
            cmd.invalidate(InvalidationScope::ActiveOnly);
        }
        cmd
    }

    pub fn on_key_down(&mut self, key: OverlayKey, mods: OverlayModifiers) -> OverlayCommand {
        let mut cmd = OverlayCommand::default();
        self.last_click_annotation = None;
        if self.text_edit.is_some() {
            if key == OverlayKey::Escape {
                self.commit_text_edit();
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            return cmd;
        }

        match key {
            OverlayKey::Escape => {
                cmd.effect = Some(OverlayEffect::CancelSession);
            }
            OverlayKey::Tab if self.state == ScreenshotSessionState::Selecting => {
                self.color_format = self.color_format.next();
                cmd.invalidate(InvalidationScope::ActiveOnly);
            }
            OverlayKey::Char(b'C')
                if !mods.ctrl && self.state == ScreenshotSessionState::Selecting =>
            {
                cmd.effect = Some(OverlayEffect::CopyColorAtCursor);
            }
            OverlayKey::Char(b'Z') if mods.ctrl => {
                let changed = if mods.shift {
                    self.doc.redo()
                } else {
                    self.doc.undo()
                };
                if changed {
                    self.doc_revision += 1;
                    self.mosaic_revision += 1;
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
            OverlayKey::Char(b'Y') if mods.ctrl => {
                if self.doc.redo() {
                    self.doc_revision += 1;
                    self.mosaic_revision += 1;
                    cmd.invalidate(InvalidationScope::ActiveOnly);
                }
            }
            OverlayKey::Char(b'S')
                if mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: !mods.shift,
                    save_as: mods.shift,
                    pin_mode: false,
                });
            }
            OverlayKey::Char(b'C')
                if mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: false,
                });
            }
            OverlayKey::Return if self.state == ScreenshotSessionState::Annotating => {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: false,
                });
            }
            OverlayKey::Char(b'P')
                if !mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                cmd.effect = Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: true,
                });
            }
            OverlayKey::Char(b'O')
                if !mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                cmd.effect = Some(OverlayEffect::RunOcrAndQr);
            }
            OverlayKey::Char(b'B')
                if !mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                return self.toggle_beautify(mods.shift);
            }
            OverlayKey::Char(b'R')
                if !mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                cmd.effect = Some(OverlayEffect::RunPrivacyRedact);
            }
            OverlayKey::Char(b'L')
                if !mods.ctrl && self.state == ScreenshotSessionState::Annotating =>
            {
                if !self.is_stitched_review()
                    && let Some(sel) = self.selection
                {
                    cmd.effect = Some(OverlayEffect::RunScrollCapture(sel.rect));
                }
            }
            OverlayKey::Delete | OverlayKey::Backspace => {
                if let Some(sel_id) = self.doc.selected_id() {
                    let was_mosaic = self
                        .doc
                        .get(sel_id)
                        .is_some_and(|a| matches!(a.kind, AnnotationKind::Mosaic { .. }));
                    if self.doc.remove(sel_id) {
                        self.doc_revision += 1;
                        if was_mosaic {
                            self.mosaic_revision += 1;
                        }
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                }
            }
            OverlayKey::Left | OverlayKey::Right | OverlayKey::Up | OverlayKey::Down
                if self.state == ScreenshotSessionState::Annotating =>
            {
                if let Some(sr) = &mut self.stitched_review {
                    let step = if mods.shift { 180 } else { 60 };
                    let delta = match key {
                        OverlayKey::Up => -step,
                        OverlayKey::Down => step,
                        _ => 0,
                    };
                    if delta != 0 && sr.scroll_by(delta) {
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                } else {
                    let step = if mods.shift { 10 } else { 1 };
                    let (dx, dy) = match key {
                        OverlayKey::Left => (-step, 0),
                        OverlayKey::Right => (step, 0),
                        OverlayKey::Up => (0, -step),
                        OverlayKey::Down => (0, step),
                        _ => (0, 0),
                    };
                    if let Some(bounds) = self.monitor_bounds.get(self.active_monitor).copied()
                        && let Some(sel) = &mut self.selection
                    {
                        sel.nudge(dx, dy, bounds);
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                }
            }
            OverlayKey::PageUp | OverlayKey::PageDown | OverlayKey::Home | OverlayKey::End
                if self.state == ScreenshotSessionState::Annotating =>
            {
                if let Some(sr) = &mut self.stitched_review {
                    let page = (sr.viewport_rect.height - 40).max(80);
                    let changed = match key {
                        OverlayKey::PageUp => sr.scroll_by(-page),
                        OverlayKey::PageDown => sr.scroll_by(page),
                        OverlayKey::Home => sr.scroll_to(0),
                        OverlayKey::End => sr.scroll_to(sr.max_scroll_y()),
                        _ => false,
                    };
                    if changed {
                        cmd.invalidate(InvalidationScope::ActiveOnly);
                    }
                }
            }
            OverlayKey::Char(ch)
                if self.state == ScreenshotSessionState::Annotating
                    && (b'1'..=b'9').contains(&ch) =>
            {
                let idx = (ch - b'1') as usize;
                if let Some(&tool) = ScreenshotTool::ALL.get(idx) {
                    return self.execute_toolbar_action(ToolbarAction::Tool(tool), mods.shift);
                }
            }
            _ => {}
        }
        cmd
    }
}

pub fn toolbar_tooltip(action: ToolbarAction, lang: UiLanguage) -> &'static str {
    match (action, lang) {
        (ToolbarAction::Tool(ScreenshotTool::Rect), UiLanguage::Zh) => "矩形 (1)",
        (ToolbarAction::Tool(ScreenshotTool::Rect), UiLanguage::En) => "Rect (1)",
        (ToolbarAction::Tool(ScreenshotTool::Ellipse), UiLanguage::Zh) => "椭圆 (2)",
        (ToolbarAction::Tool(ScreenshotTool::Ellipse), UiLanguage::En) => "Ellipse (2)",
        (ToolbarAction::Tool(ScreenshotTool::Arrow), UiLanguage::Zh) => "箭头 (3)",
        (ToolbarAction::Tool(ScreenshotTool::Arrow), UiLanguage::En) => "Arrow (3)",
        (ToolbarAction::Tool(ScreenshotTool::Line), UiLanguage::Zh) => "直线 (4)",
        (ToolbarAction::Tool(ScreenshotTool::Line), UiLanguage::En) => "Line (4)",
        (ToolbarAction::Tool(ScreenshotTool::Freehand), UiLanguage::Zh) => "画笔 (5)",
        (ToolbarAction::Tool(ScreenshotTool::Freehand), UiLanguage::En) => "Pen (5)",
        (ToolbarAction::Tool(ScreenshotTool::Highlighter), UiLanguage::Zh) => "荧光笔 (6)",
        (ToolbarAction::Tool(ScreenshotTool::Highlighter), UiLanguage::En) => "Highlighter (6)",
        (ToolbarAction::Tool(ScreenshotTool::Mosaic), UiLanguage::Zh) => "马赛克/模糊 (7)",
        (ToolbarAction::Tool(ScreenshotTool::Mosaic), UiLanguage::En) => "Mosaic/Blur (7)",
        (ToolbarAction::Tool(ScreenshotTool::Text), UiLanguage::Zh) => "文字 (8)",
        (ToolbarAction::Tool(ScreenshotTool::Text), UiLanguage::En) => "Text (8)",
        (ToolbarAction::Tool(ScreenshotTool::StepBadge), UiLanguage::Zh) => "序号标注 (9)",
        (ToolbarAction::Tool(ScreenshotTool::StepBadge), UiLanguage::En) => "Step Badge (9)",
        (ToolbarAction::Tool(ScreenshotTool::Select), UiLanguage::Zh) => "选择",
        (ToolbarAction::Tool(ScreenshotTool::Select), UiLanguage::En) => "Select",
        (ToolbarAction::Undo, UiLanguage::Zh) => "撤销 (Ctrl+Z)",
        (ToolbarAction::Undo, UiLanguage::En) => "Undo (Ctrl+Z)",
        (ToolbarAction::Redo, UiLanguage::Zh) => "重做 (Ctrl+Y)",
        (ToolbarAction::Redo, UiLanguage::En) => "Redo (Ctrl+Y)",
        (ToolbarAction::Beautify, UiLanguage::Zh) => "美化套壳 (B / Shift+B)",
        (ToolbarAction::Beautify, UiLanguage::En) => "Beautify (B / Shift+B)",
        (ToolbarAction::PrivacyRedact, UiLanguage::Zh) => "一键隐私打码 (R)",
        (ToolbarAction::PrivacyRedact, UiLanguage::En) => "Privacy Redact (R)",
        (ToolbarAction::Ocr, UiLanguage::Zh) => "提取文字/二维码 (O)",
        (ToolbarAction::Ocr, UiLanguage::En) => "OCR / QR (O)",
        (ToolbarAction::ScrollCapture, UiLanguage::Zh) => "滚动长截图 (L)",
        (ToolbarAction::ScrollCapture, UiLanguage::En) => "Scroll Capture (L)",
        (ToolbarAction::Pin, UiLanguage::Zh) => "桌面贴图 (P)",
        (ToolbarAction::Pin, UiLanguage::En) => "Pin to Screen (P)",
        (ToolbarAction::Save, UiLanguage::Zh) => "保存文件 (Ctrl+S)",
        (ToolbarAction::Save, UiLanguage::En) => "Save (Ctrl+S)",
        (ToolbarAction::SaveAs, UiLanguage::Zh) => "另存为 (Ctrl+Shift+S)",
        (ToolbarAction::SaveAs, UiLanguage::En) => "Save As (Ctrl+Shift+S)",
        (ToolbarAction::Cancel, UiLanguage::Zh) => "取消 (Esc)",
        (ToolbarAction::Cancel, UiLanguage::En) => "Cancel (Esc)",
        (ToolbarAction::Done, UiLanguage::Zh) => "完成复制 (Enter)",
        (ToolbarAction::Done, UiLanguage::En) => "Finish (Enter)",
    }
}

#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, PartialEq)]
struct ActiveBrushSnapshot {
    id: u64,
    mode: MosaicMode,
    intensity_bits: u32,
    stroke_width_bits: u32,
    point_count: usize,
    first_point: PointF32,
    last_point: PointF32,
}

#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, Default)]
pub(crate) struct MosaicSyncTracker {
    bounds: Option<RectI32>,
    item_count: usize,
    mosaic_count: usize,
    active_brush: Option<ActiveBrushSnapshot>,
}

#[cfg_attr(not(windows), allow(dead_code))]
fn count_mosaic_items(items: &[Annotation]) -> usize {
    items
        .iter()
        .filter(|a| matches!(a.kind, AnnotationKind::Mosaic { .. }))
        .count()
}

#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn union_opt_rect(a: Option<RectI32>, b: Option<RectI32>) -> Option<RectI32> {
    match (a, b) {
        (Some(ra), Some(rb)) => Some(RectI32::from_corners(
            ra.x.min(rb.x),
            ra.y.min(rb.y),
            ra.right().max(rb.right()),
            ra.bottom().max(rb.bottom()),
        )),
        (Some(r), None) | (None, Some(r)) => Some(r),
        (None, None) => None,
    }
}

#[cfg_attr(not(windows), allow(dead_code))]
impl MosaicSyncTracker {
    pub(crate) fn reset(&mut self) {
        *self = Self::default();
    }

    /// Computes the local dirty rectangle to redraw for the current `items` snapshot.
    /// When the revision only appended points to the trailing active `MosaicShape::Brush`
    /// without deleting, reordering, translating, or mutating style/intensity, returns only
    /// the newly added segment(s) expanded by brush radius (+ safety margin) clamped to the
    /// frame. Otherwise falls back to `union_opt_rect(prev_bounds, cur_bounds)`.
    pub(crate) fn plan_dirty_rect(
        &self,
        width: u32,
        height: u32,
        origin: (i32, i32),
        items: &[Annotation],
        cur_bounds: Option<RectI32>,
    ) -> Option<RectI32> {
        if let Some(prev) = &self.active_brush
            && items.len() == self.item_count
            && let Some(last) = items.last()
            && last.id == prev.id
            && let AnnotationKind::Mosaic {
                mode,
                shape: MosaicShape::Brush(pts),
                intensity,
            } = &last.kind
            && *mode == prev.mode
            && intensity.to_bits() == prev.intensity_bits
            && last.style.stroke_width.to_bits() == prev.stroke_width_bits
            && pts.len() > prev.point_count
            && prev.point_count >= 1
            && pts[0] == prev.first_point
            && pts[prev.point_count - 1] == prev.last_point
            && count_mosaic_items(items) == self.mosaic_count
        {
            let w = width as i32;
            let h = height as i32;
            if w <= 0 || h <= 0 {
                return None;
            }
            let pad = crate::compositor::brush_radius_px(last.style.stroke_width) + 2;
            let mut min_x = i32::MAX;
            let mut min_y = i32::MAX;
            let mut max_x = i32::MIN;
            let mut max_y = i32::MIN;
            for p in &pts[(prev.point_count - 1)..] {
                let lx = p.x - origin.0 as f32;
                let ly = p.y - origin.1 as f32;
                min_x = min_x.min(lx.floor() as i32 - pad);
                min_y = min_y.min(ly.floor() as i32 - pad);
                max_x = max_x.max(lx.ceil() as i32 + pad);
                max_y = max_y.max(ly.ceil() as i32 + pad);
            }
            let x0 = min_x.clamp(0, w);
            let y0 = min_y.clamp(0, h);
            let x1 = max_x.clamp(0, w);
            let y1 = max_y.clamp(0, h);
            return if x1 <= x0 || y1 <= y0 {
                None
            } else {
                Some(RectI32::new(x0, y0, x1 - x0, y1 - y0))
            };
        }

        union_opt_rect(self.bounds, cur_bounds)
    }

    pub(crate) fn commit(&mut self, cur_bounds: Option<RectI32>, items: &[Annotation]) {
        self.bounds = cur_bounds;
        self.item_count = items.len();
        self.mosaic_count = count_mosaic_items(items);
        self.active_brush = items.last().and_then(|last| {
            let AnnotationKind::Mosaic {
                mode,
                shape: MosaicShape::Brush(pts),
                intensity,
            } = &last.kind
            else {
                return None;
            };
            let first_point = *pts.first()?;
            let last_point = *pts.last()?;
            Some(ActiveBrushSnapshot {
                id: last.id,
                mode: *mode,
                intensity_bits: intensity.to_bits(),
                stroke_width_bits: last.style.stroke_width.to_bits(),
                point_count: pts.len(),
                first_point,
                last_point,
            })
        });
    }
}

/// Tier 1 cache key for cropped & annotation-flattened pixels (independent of beautify preset).
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct BeautifyFlattenKey {
    pub selection: RectI32,
    pub doc_revision: u64,
}

/// Tier 2 cache key for the live beautify backdrop preview bitmap in the overlay.
/// Rebuilt when the selection bounds, document revision, or preset changes; preset-only changes
/// reuse the Tier 1 flattened pixel buffer keyed by [`BeautifyFlattenKey`].
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct BeautifyPreviewKey {
    pub selection: RectI32,
    pub doc_revision: u64,
    pub preset: BeautifyPreset,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl BeautifyPreviewKey {
    pub(crate) const fn flatten_key(self) -> BeautifyFlattenKey {
        BeautifyFlattenKey {
            selection: self.selection,
            doc_revision: self.doc_revision,
        }
    }
}

/// Computes the monitor-local destination rectangle for a beautified selection preview so the
/// inner screenshot card aligns pixel-for-pixel with `sel_local`.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn beautify_preview_rect(
    sel_local: RectI32,
    options: &BeautifyOptions,
) -> Option<RectI32> {
    if sel_local.width <= 0 || sel_local.height <= 0 {
        return None;
    }
    let w = sel_local.width as u32;
    let h = sel_local.height as u32;
    let (out_w, out_h) = beautify_output_dimensions(w, h, options);
    let pad_x = out_w.saturating_sub(w) / 2;
    let header_h = if options.show_window_dots && w >= 96 {
        28u32
    } else {
        0u32
    };
    let pad_y = out_h.saturating_sub(h.saturating_add(header_h)) / 2;
    Some(RectI32::new(
        sel_local.x.saturating_sub(pad_x as i32),
        sel_local.y.saturating_sub((pad_y + header_h) as i32),
        out_w as i32,
        out_h as i32,
    ))
}

/// Tier 1 CPU-side cropped and flattened pixel buffer keyed by `(selection, doc_revision)`.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct CachedFlattenedSelection {
    pub selection_px: RectI32,
    pub raw_w: u32,
    pub raw_h: u32,
    pub flattened: Vec<u8>,
}

/// Tier 2 CPU-side beautified (framed) pixel buffer keyed by `(selection, doc_revision, preset)`.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct CachedFramedPreview {
    pub beautified_w: u32,
    pub beautified_h: u32,
    pub framed: Vec<u8>,
}

/// Combined CPU-side flattened and beautified pixel buffers cached alongside a live beautify
/// preview so `finish_capture` / `export_and_complete` can reuse them directly when keys match.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct CachedBeautifyExport {
    pub selection_px: RectI32,
    pub raw_w: u32,
    pub raw_h: u32,
    pub flattened: Vec<u8>,
    pub beautified_w: u32,
    pub beautified_h: u32,
    pub framed: Vec<u8>,
}

/// Final pixel payload resolved for export or pin handoff.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct ResolvedCaptureExport {
    pub selection_px: RectI32,
    pub width: u32,
    pub height: u32,
    pub bgra: Vec<u8>,
    pub raw_unbeautified: Option<(u32, u32, Vec<u8>)>,
}

/// Pure cross-platform two-tier cache state tracker for the live beautify backdrop preview.
///
/// - **Tier 1 (`flatten_key`, `cached_flattened`)**: keyed by `(selection, doc_revision)` so
///   switching `BeautifyPreset` (`Shift+B`) reuses the flattened pixels without re-cropping or
///   re-running WIC/Direct2D annotation flattening.
/// - **Tier 2 (`key`, `draw_rect`, `cached_framed`)**: keyed by `(selection, doc_revision, preset)`
///   storing the framed beautified pixels and monitor-local draw rect.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, Default)]
pub(crate) struct BeautifyPreviewPlan {
    flatten_key: Option<BeautifyFlattenKey>,
    cached_flattened: Option<CachedFlattenedSelection>,
    key: Option<BeautifyPreviewKey>,
    draw_rect: Option<RectI32>,
    cached_framed: Option<CachedFramedPreview>,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl BeautifyPreviewPlan {
    pub(crate) fn reset(&mut self) {
        self.flatten_key = None;
        self.cached_flattened = None;
        self.key = None;
        self.draw_rect = None;
        self.cached_framed = None;
    }

    /// Returns `true` when the cached preview needs to be rebuilt for `desired`.
    pub(crate) fn needs_rebuild(&self, desired: BeautifyPreviewKey, has_bitmap: bool) -> bool {
        !has_bitmap || self.key != Some(desired)
    }

    #[cfg(test)]
    pub(crate) fn commit(&mut self, key: BeautifyPreviewKey, draw_rect: RectI32) {
        self.flatten_key = None;
        self.cached_flattened = None;
        self.key = Some(key);
        self.draw_rect = Some(draw_rect);
        self.cached_framed = None;
    }

    pub(crate) fn commit_framed(
        &mut self,
        key: BeautifyPreviewKey,
        draw_rect: RectI32,
        framed: CachedFramedPreview,
    ) {
        self.key = Some(key);
        self.draw_rect = Some(draw_rect);
        self.cached_framed = Some(framed);
    }

    pub(crate) fn commit_with_export(
        &mut self,
        key: BeautifyPreviewKey,
        draw_rect: RectI32,
        export: CachedBeautifyExport,
    ) {
        self.flatten_key = Some(key.flatten_key());
        self.cached_flattened = Some(CachedFlattenedSelection {
            selection_px: export.selection_px,
            raw_w: export.raw_w,
            raw_h: export.raw_h,
            flattened: export.flattened,
        });
        self.key = Some(key);
        self.draw_rect = Some(draw_rect);
        self.cached_framed = Some(CachedFramedPreview {
            beautified_w: export.beautified_w,
            beautified_h: export.beautified_h,
            framed: export.framed,
        });
    }

    pub(crate) fn clear_cached_export(&mut self) {
        self.flatten_key = None;
        self.cached_flattened = None;
        self.cached_framed = None;
    }

    /// Returns a reference to the Tier 1 flattened cache iff `self.flatten_key == Some(desired)`.
    pub(crate) fn cached_flattened_for(
        &self,
        desired: BeautifyFlattenKey,
    ) -> Option<&CachedFlattenedSelection> {
        if self.flatten_key == Some(desired) {
            self.cached_flattened.as_ref()
        } else {
            None
        }
    }

    /// Drops stale CPU export buffers: Tier 2 is dropped whenever `desired` no longer matches
    /// `self.key`, while Tier 1 (`cached_flattened`) is preserved if `(selection, doc_revision)`
    /// still matches and dropped otherwise.
    pub(crate) fn invalidate_export_if_stale(&mut self, desired: BeautifyPreviewKey) {
        if self.key != Some(desired) {
            self.cached_framed = None;
        }
        if self.flatten_key != Some(desired.flatten_key()) {
            self.flatten_key = None;
            self.cached_flattened = None;
        }
    }

    /// Consumes and returns both Tier 1 and Tier 2 CPU export buffers iff `self.key == Some(desired)`
    /// and `self.flatten_key == Some(desired.flatten_key())`.
    ///
    /// On a Tier 2 miss (e.g. preset changed), drops Tier 2 while preserving Tier 1 if its
    /// `(selection, doc_revision)` key still matches so callers can fall back to
    /// [`Self::take_matching_flattened`].
    pub(crate) fn take_matching_export(
        &mut self,
        desired: BeautifyPreviewKey,
    ) -> Option<CachedBeautifyExport> {
        let flat_key = desired.flatten_key();
        if self.key == Some(desired)
            && self.flatten_key == Some(flat_key)
            && let (Some(flat), Some(framed)) =
                (self.cached_flattened.take(), self.cached_framed.take())
        {
            self.flatten_key = None;
            return Some(CachedBeautifyExport {
                selection_px: flat.selection_px,
                raw_w: flat.raw_w,
                raw_h: flat.raw_h,
                flattened: flat.flattened,
                beautified_w: framed.beautified_w,
                beautified_h: framed.beautified_h,
                framed: framed.framed,
            });
        }
        self.invalidate_export_if_stale(desired);
        None
    }

    /// Consumes and returns the Tier 1 flattened buffer iff `self.flatten_key == Some(desired)`.
    pub(crate) fn take_matching_flattened(
        &mut self,
        desired: BeautifyFlattenKey,
    ) -> Option<CachedFlattenedSelection> {
        if self.flatten_key == Some(desired) {
            self.flatten_key = None;
            self.cached_flattened.take()
        } else {
            self.flatten_key = None;
            self.cached_flattened = None;
            None
        }
    }

    pub(crate) fn draw_rect(&self) -> Option<RectI32> {
        self.draw_rect
    }

    #[cfg(test)]
    pub(crate) fn cached_key(&self) -> Option<BeautifyPreviewKey> {
        self.key
    }

    #[cfg(test)]
    pub(crate) fn has_cached_flattened(&self) -> bool {
        self.cached_flattened.is_some()
    }

    #[cfg(test)]
    pub(crate) fn has_cached_export(&self) -> bool {
        self.cached_flattened.is_some() && self.cached_framed.is_some()
    }
}

/// Pure cross-platform state machine for `MonitorOverlay::sync_beautify_preview`.
///
/// Decouples Tier 1 flattened pixels `(selection, doc_revision)` from Tier 2 framed output
/// `(selection, doc_revision, preset)` so preset-only changes skip cropping and annotation
/// flattening while still re-framing and uploading the GPU bitmap.
#[cfg_attr(not(windows), allow(dead_code))]
#[allow(clippy::too_many_arguments)]
pub(crate) fn sync_beautify_preview_with<B, E, FFlat, FBeaut, FUpload>(
    plan: &mut BeautifyPreviewPlan,
    bitmap: &mut Option<B>,
    enabled: bool,
    selection: Option<RectI32>,
    frame_origin: (i32, i32),
    doc_revision: u64,
    preset: BeautifyPreset,
    defer_rebuild: bool,
    has_render_target: bool,
    flatten_fn: FFlat,
    beautify_fn: FBeaut,
    upload_fn: FUpload,
) where
    FFlat: FnOnce(RectI32) -> Option<(RectI32, u32, u32, Vec<u8>)>,
    FBeaut: FnOnce(u32, u32, &[u8], &BeautifyOptions) -> (u32, u32, Vec<u8>),
    FUpload: FnOnce(u32, u32, &[u8]) -> Result<B, E>,
{
    if !enabled {
        *bitmap = None;
        plan.reset();
        return;
    }
    let Some(sel_rect) = selection else {
        *bitmap = None;
        plan.reset();
        return;
    };
    let key = BeautifyPreviewKey {
        selection: sel_rect,
        doc_revision,
        preset,
    };
    if !plan.needs_rebuild(key, bitmap.is_some()) {
        return;
    }
    if defer_rebuild && bitmap.is_some() {
        plan.invalidate_export_if_stale(key);
        return;
    }
    plan.invalidate_export_if_stale(key);
    if !has_render_target {
        return;
    }
    let opts = BeautifyOptions {
        preset,
        ..Default::default()
    };
    let sel_local = RectI32::new(
        sel_rect.x - frame_origin.0,
        sel_rect.y - frame_origin.1,
        sel_rect.width,
        sel_rect.height,
    );
    let Some(draw_rect) = beautify_preview_rect(sel_local, &opts) else {
        return;
    };

    if let Some(cached_flat) = plan.cached_flattened_for(key.flatten_key()) {
        let (bw, bh, framed) = beautify_fn(
            cached_flat.raw_w,
            cached_flat.raw_h,
            &cached_flat.flattened,
            &opts,
        );
        if let Ok(bmp) = upload_fn(bw, bh, &framed) {
            *bitmap = Some(bmp);
            plan.commit_framed(
                key,
                draw_rect,
                CachedFramedPreview {
                    beautified_w: bw,
                    beautified_h: bh,
                    framed,
                },
            );
        }
        return;
    }

    let Some((selection_px, w, h, flattened)) = flatten_fn(sel_rect) else {
        return;
    };
    let (bw, bh, framed) = beautify_fn(w, h, &flattened, &opts);
    if let Ok(bmp) = upload_fn(bw, bh, &framed) {
        *bitmap = Some(bmp);
        plan.commit_with_export(
            key,
            draw_rect,
            CachedBeautifyExport {
                selection_px,
                raw_w: w,
                raw_h: h,
                flattened,
                beautified_w: bw,
                beautified_h: bh,
                framed,
            },
        );
    }
}

/// Resolves the final pixels for `finish_capture` / `export_and_complete`, reusing the cached
/// preview buffers from `plan` when `beautify_enabled` is true:
/// - Full Tier 1 + Tier 2 hit: returns both `framed` and (for `pin_mode`) `flattened` directly.
/// - Tier 1 hit only (e.g. preset changed while deferred): reuses `flattened` and only runs
///   `beautify_fn`.
/// - Otherwise clears stale caches and computes via `flatten_fn` (and `beautify_fn` if enabled).
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn resolve_beautify_export_with<FFlat, FBeaut>(
    plan: &mut BeautifyPreviewPlan,
    beautify_enabled: bool,
    key: BeautifyPreviewKey,
    pin_mode: bool,
    flatten_fn: FFlat,
    beautify_fn: FBeaut,
) -> Option<ResolvedCaptureExport>
where
    FFlat: FnOnce() -> Option<(RectI32, u32, u32, Vec<u8>)>,
    FBeaut: FnOnce(u32, u32, &[u8], &BeautifyOptions) -> (u32, u32, Vec<u8>),
{
    if beautify_enabled {
        if let Some(cached) = plan.take_matching_export(key) {
            let raw_unbeautified = if pin_mode {
                Some((cached.raw_w, cached.raw_h, cached.flattened))
            } else {
                None
            };
            return Some(ResolvedCaptureExport {
                selection_px: cached.selection_px,
                width: cached.beautified_w,
                height: cached.beautified_h,
                bgra: cached.framed,
                raw_unbeautified,
            });
        }
        if let Some(cached_flat) = plan.take_matching_flattened(key.flatten_key()) {
            let opts = BeautifyOptions {
                preset: key.preset,
                ..Default::default()
            };
            let (bw, bh, framed) = beautify_fn(
                cached_flat.raw_w,
                cached_flat.raw_h,
                &cached_flat.flattened,
                &opts,
            );
            let raw_unbeautified = if pin_mode {
                Some((cached_flat.raw_w, cached_flat.raw_h, cached_flat.flattened))
            } else {
                None
            };
            return Some(ResolvedCaptureExport {
                selection_px: cached_flat.selection_px,
                width: bw,
                height: bh,
                bgra: framed,
                raw_unbeautified,
            });
        }
    }

    plan.clear_cached_export();
    let (selection_px, w, h, flattened) = flatten_fn()?;
    if !beautify_enabled {
        return Some(ResolvedCaptureExport {
            selection_px,
            width: w,
            height: h,
            bgra: flattened,
            raw_unbeautified: None,
        });
    }

    let opts = BeautifyOptions {
        preset: key.preset,
        ..Default::default()
    };
    let (bw, bh, framed) = beautify_fn(w, h, &flattened, &opts);
    let raw_unbeautified = if pin_mode {
        Some((w, h, flattened))
    } else {
        None
    };
    Some(ResolvedCaptureExport {
        selection_px,
        width: bw,
        height: bh,
        bgra: framed,
        raw_unbeautified,
    })
}

/// Distinguishes background OCR + QR extraction from background privacy redaction.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum AsyncOcrKind {
    OcrAndQr,
    PrivacyRedact,
}

/// Completed payload produced by a background recognition worker.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, PartialEq)]
pub(crate) enum AsyncOcrPayload {
    OcrAndQr(OcrExtraction),
    PrivacyRedact { annotations: Vec<AnnotationKind> },
}

/// Stamped completion record stored in the shared result slot.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct AsyncOcrResult {
    pub request_id: u64,
    pub payload: AsyncOcrPayload,
}

/// Outcome of applying an `AsyncOcrPayload` to `OverlayInteractionState`.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, PartialEq)]
pub(crate) enum AsyncOcrApplyOutcome {
    CompleteOcr {
        text: String,
        qr_count: usize,
    },
    StayInOverlay {
        cmd: OverlayCommand,
        redacted_count: usize,
    },
}

/// Generation-guarded coordinator for background OCR / privacy-redaction tasks.
///
/// Every trigger increments `latest_request_id`, superseding any previous in-flight work.
/// Cancellation also increments `latest_request_id` and clears the result slot so stale
/// completions from earlier requests or closed sessions are silently discarded.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Default)]
pub(crate) struct AsyncOcrCoordinator {
    latest_request_id: Arc<AtomicU64>,
    in_flight: Option<(u64, AsyncOcrKind)>,
    result_slot: Arc<Mutex<Option<AsyncOcrResult>>>,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl AsyncOcrCoordinator {
    /// Starts a new generation, invalidating any previous in-flight request and clearing
    /// any unread stale result.
    pub(crate) fn begin_request(
        &mut self,
        kind: AsyncOcrKind,
    ) -> (u64, Arc<AtomicU64>, Arc<Mutex<Option<AsyncOcrResult>>>) {
        let request_id = self.latest_request_id.fetch_add(1, Ordering::AcqRel) + 1;
        self.in_flight = Some((request_id, kind));
        if let Ok(mut slot) = self.result_slot.lock() {
            *slot = None;
        }
        (
            request_id,
            Arc::clone(&self.latest_request_id),
            Arc::clone(&self.result_slot),
        )
    }

    /// Called by a background worker thread once recognition finishes.
    /// Returns `true` if `request_id` is still current and the payload was stored (meaning
    /// the caller should wake the UI thread); returns `false` if the request was superseded
    /// or cancelled.
    pub(crate) fn complete_request(
        latest_request_id: &AtomicU64,
        result_slot: &Mutex<Option<AsyncOcrResult>>,
        request_id: u64,
        payload: AsyncOcrPayload,
    ) -> bool {
        if latest_request_id.load(Ordering::Acquire) != request_id {
            return false;
        }
        let Ok(mut slot) = result_slot.lock() else {
            return false;
        };
        if latest_request_id.load(Ordering::Acquire) != request_id {
            return false;
        }
        *slot = Some(AsyncOcrResult {
            request_id,
            payload,
        });
        true
    }

    /// Takes a completed payload on the UI thread if and only if it matches the latest
    /// active `request_id`. Any stale payload is silently discarded.
    pub(crate) fn take_ready_result(&mut self) -> Option<AsyncOcrPayload> {
        let (expected_id, _) = self.in_flight?;
        let current_id = self.latest_request_id.load(Ordering::Acquire);
        if expected_id != current_id {
            self.in_flight = None;
            return None;
        }
        let mut slot = self.result_slot.lock().ok()?;
        let res = slot.take()?;
        if res.request_id != current_id {
            return None;
        }
        self.in_flight = None;
        Some(res.payload)
    }

    /// Invalidates any in-flight request and drops any buffered result.
    pub(crate) fn cancel(&mut self) {
        self.latest_request_id.fetch_add(1, Ordering::AcqRel);
        self.in_flight = None;
        if let Ok(mut slot) = self.result_slot.lock() {
            *slot = None;
        }
    }

    #[cfg(test)]
    pub(crate) fn current_request_id(&self) -> u64 {
        self.latest_request_id.load(Ordering::Acquire)
    }

    #[cfg(test)]
    pub(crate) fn is_in_flight(&self) -> bool {
        self.in_flight.is_some()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CaptureExportOutcome {
    pub png_bytes: Vec<u8>,
    pub saved_path: Option<PathBuf>,
    pub save_failed: bool,
    pub drag_file_path: Option<PathBuf>,
    pub copied_to_clipboard: bool,
}

/// Coordinates image encoding, clipboard copy, disk saving, and gallery/drag fallback for all
/// screenshot finalization paths so PNG/WebP-fallback saves encode PNG at most once and JPEG
/// disk-only saves skip unused PNG encoding unless disk saving fails.
pub fn export_captured_image_with<FEncode, FCopy, FSave, FCache>(
    requested_format: ScreenshotFormat,
    save_attempted: bool,
    copy_attempted: bool,
    mut encode: FEncode,
    mut copy_clipboard: FCopy,
    mut save_encoded: FSave,
    mut write_drag_cache: FCache,
) -> CaptureExportOutcome
where
    FEncode: FnMut(ScreenshotFormat) -> Result<(Vec<u8>, ScreenshotFormat), CaptureError>,
    FCopy: FnMut(&[u8]) -> Result<(), CaptureError>,
    FSave: FnMut(ScreenshotFormat, &[u8]) -> Result<PathBuf, CaptureError>,
    FCache: FnMut(&[u8]) -> Result<PathBuf, CaptureError>,
{
    let disk_format = resolve_wic_output_format(requested_format);
    let need_png_upfront =
        copy_attempted || !save_attempted || disk_format == ScreenshotFormat::Png;

    let mut png_bytes = if need_png_upfront {
        encode(ScreenshotFormat::Png)
            .map(|(b, _)| b)
            .unwrap_or_default()
    } else {
        Vec::new()
    };

    let copied_to_clipboard = if copy_attempted {
        copy_clipboard(&png_bytes).is_ok()
    } else {
        false
    };

    let mut saved_path: Option<PathBuf> = None;
    if save_attempted {
        if disk_format == ScreenshotFormat::Png {
            if !png_bytes.is_empty()
                && let Ok(path) = save_encoded(ScreenshotFormat::Png, &png_bytes)
            {
                saved_path = Some(path);
            }
        } else if let Ok((encoded, actual_format)) = encode(disk_format)
            && let Ok(path) = save_encoded(actual_format, &encoded)
        {
            saved_path = Some(path);
        }
    }
    let save_failed = save_attempted && saved_path.is_none();

    if saved_path.is_none() && !need_png_upfront {
        png_bytes = encode(ScreenshotFormat::Png)
            .map(|(b, _)| b)
            .unwrap_or_default();
    }

    let drag_file_path = if let Some(saved) = &saved_path {
        Some(saved.clone())
    } else if !png_bytes.is_empty() {
        write_drag_cache(&png_bytes).ok()
    } else {
        None
    };

    CaptureExportOutcome {
        png_bytes,
        saved_path,
        save_failed,
        drag_file_path,
        copied_to_clipboard,
    }
}

/// Resolves orthogonal `(copy_attempted, save_attempted)` flags for interactive overlay completion.
/// In non-pin mode, `save_attempted` is true whenever explicit Save, Save As, or `auto_save_on_finish`
/// is active, independently of clipboard copy.
pub fn resolve_interactive_export_flags(
    save_to_disk: bool,
    save_as: bool,
    pin_mode: bool,
    auto_copy_on_finish: bool,
    auto_save_on_finish: bool,
) -> (bool, bool) {
    if pin_mode {
        (auto_copy_on_finish, false)
    } else {
        let copy_attempted = (!save_to_disk && !save_as) || auto_copy_on_finish;
        let save_attempted = save_to_disk || save_as || auto_save_on_finish;
        (copy_attempted, save_attempted)
    }
}

/// Resolves orthogonal `(copy_attempted, save_attempted)` flags for overlay-less direct captures
/// (repeat last region, full screen, active window). Allows copy and save simultaneously while
/// preserving disk save as a fallback when both toggles are disabled.
pub fn resolve_direct_export_flags(
    auto_copy_on_finish: bool,
    auto_save_on_finish: bool,
) -> (bool, bool) {
    let copy_attempted = auto_copy_on_finish;
    let save_attempted = auto_save_on_finish || !copy_attempted;
    (copy_attempted, save_attempted)
}

#[cfg(windows)]
pub use win32::{
    capture_active_window, capture_fullscreen, capture_repeat_last_region, run_screenshot_session,
};

#[cfg(windows)]
mod win32 {
    use std::cell::RefCell;
    use std::ffi::c_void;
    use std::path::PathBuf;
    use std::rc::Rc;
    use std::sync::atomic::{AtomicIsize, AtomicU64, Ordering};
    use std::sync::{Arc, Mutex, OnceLock, mpsc};

    use dland_core::annotation::{
        Annotation, AnnotationDocument, AnnotationKind, AnnotationStyle, MosaicMode, PointF32,
        RectI32, Rgba, WECHAT_PALETTE,
    };
    use dland_core::centering::MonitorDescriptor;
    use dland_core::config::{ScreenshotConfig, ScreenshotFormat, UiLanguage};
    use windows::Win32::Foundation::{
        D2DERR_RECREATE_TARGET, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM,
    };
    use windows::Win32::Graphics::Direct2D::Common::{
        D2D_RECT_F, D2D_RECT_U, D2D_SIZE_U, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F,
        D2D1_PIXEL_FORMAT,
    };
    use windows::Win32::Graphics::Direct2D::{
        D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, D2D1_BITMAP_PROPERTIES,
        D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT, D2D1_FACTORY_TYPE_SINGLE_THREADED,
        D2D1_HWND_RENDER_TARGET_PROPERTIES, D2D1_PRESENT_OPTIONS_NONE,
        D2D1_RENDER_TARGET_PROPERTIES, D2D1_ROUNDED_RECT, D2D1CreateFactory, ID2D1Bitmap,
        ID2D1Factory, ID2D1HwndRenderTarget, ID2D1RenderTarget, ID2D1SolidColorBrush,
    };
    use windows::Win32::Graphics::DirectWrite::{
        DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL,
        DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_WORD_WRAPPING_NO_WRAP,
        DWriteCreateFactory, IDWriteFactory, IDWriteTextFormat,
    };
    use windows::Win32::Graphics::Dwm::{
        DWMWA_CLOAKED, DWMWA_EXTENDED_FRAME_BOUNDS, DwmGetWindowAttribute,
    };
    use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM;
    use windows::Win32::Graphics::Gdi::{InvalidateRect, ValidateRect};
    use windows::Win32::Graphics::Imaging::{CLSID_WICImagingFactory, IWICImagingFactory};
    use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::UI::Input::Ime::{
        CANDIDATEFORM, CFS_CANDIDATEPOS, CFS_POINT, COMPOSITIONFORM, GCS_COMPSTR, GCS_RESULTSTR,
        ISC_SHOWUICOMPOSITIONWINDOW, ImmGetCompositionStringW, ImmGetContext, ImmReleaseContext,
        ImmSetCandidateWindow, ImmSetCompositionWindow,
    };
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        GetKeyState, ReleaseCapture, SetCapture, SetFocus, VK_BACK, VK_CONTROL, VK_DELETE, VK_DOWN,
        VK_END, VK_ESCAPE, VK_HOME, VK_LEFT, VK_NEXT, VK_PRIOR, VK_RETURN, VK_RIGHT, VK_SHIFT,
        VK_TAB, VK_UP,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        CS_DBLCLKS, CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GA_ROOT,
        GWLP_USERDATA, GetAncestor, GetClassNameW, GetCursorPos, GetForegroundWindow, GetMessageW,
        GetWindowLongPtrW, GetWindowRect, GetWindowThreadProcessId, IDC_CROSS, IsIconic,
        IsWindowVisible, KillTimer, LoadCursorW, MSG, PostMessageW, PostQuitMessage,
        RegisterClassExW, SW_HIDE, SW_SHOW, SW_SHOWNOACTIVATE, SetForegroundWindow, SetTimer,
        SetWindowLongPtrW, ShowWindow, TranslateMessage, WM_APP, WM_CANCELMODE, WM_CAPTURECHANGED,
        WM_CHAR, WM_ERASEBKGND, WM_IME_COMPOSITION, WM_IME_ENDCOMPOSITION, WM_IME_SETCONTEXT,
        WM_IME_STARTCOMPOSITION, WM_KEYDOWN, WM_LBUTTONDBLCLK, WM_LBUTTONDOWN, WM_LBUTTONUP,
        WM_MOUSEMOVE, WM_MOUSEWHEEL, WM_NULL, WM_PAINT, WM_RBUTTONUP, WM_TIMER, WNDCLASSEXW,
        WS_CLIPCHILDREN, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
    };
    use windows::core::{Interface, w};
    use windows_numerics::Vector2;

    use super::{
        AsyncOcrApplyOutcome, AsyncOcrCoordinator, AsyncOcrKind, AsyncOcrPayload, AsyncOcrResult,
        BeautifyPreviewKey, BeautifyPreviewPlan, DragMode, InvalidationScope, MosaicSyncTracker,
        OverlayCommand, OverlayEffect, OverlayInteractionState, OverlayKey, OverlayModifiers,
        STROKE_PRESETS, StitchedReviewState, SubbarPill, TOOLBAR_BTN_H, TOOLBAR_BTN_W, TOOLBAR_GAP,
        TOOLBAR_ITEMS, TOOLBAR_PAD_X, TOOLBAR_PAD_Y, ToolbarAction, resolve_beautify_export_with,
        resolve_direct_export_flags, resolve_interactive_export_flags, sync_beautify_preview_with,
        toolbar_tooltip,
    };
    use crate::beautify::{BeautifyOptions, BeautifyPreset, apply_beautify_frame};
    use crate::compositor::{
        brush_radius_px, mosaic_annotations_bounds, update_mosaic_annotations_region,
    };
    use crate::d2d_annot::{
        AnnotRenderCache, draw_annotation, draw_annotation_selection_chrome, draw_text_annotation,
        flatten_annotations_d2d_wic_with_context, measure_text_block, to_color_f,
    };
    use crate::dxgi::DxgiCaptureBackend;
    use crate::export::win32::{copy_text_to_clipboard, prompt_save_as_dialog};
    use crate::magnifier::{MAGNIFIER_GRID, MagnifierSnapshot, place_magnifier_rect};
    use crate::ocr::{
        detect_privacy_redactions, extract_text_and_qr_shared, recognize_words_only_shared,
    };
    use crate::scrolling::win32::{ScrollCaptureOutcome, capture_scrolling_region_with_hud};
    use crate::uia_snap::WindowSnapEngine;
    use crate::{
        ActiveWindowProbe, CaptureError, CaptureResult, CapturedFrame, ComGuard, ScreenshotOutcome,
        ScreenshotSessionState, ScreenshotTool, clamp_repeat_region, select_fullscreen_monitor,
        validate_active_window_probe,
    };

    const TIMER_OVERLAY_TOAST: usize = 701;
    const TOAST_AUTO_CLEAR_MS: u32 = 2_600;
    const WM_OVERLAY_UIA_SNAP_READY: u32 = WM_APP + 160;
    const WM_OVERLAY_OCR_DONE: u32 = WM_APP + 161;

    fn notify_overlay_ocr_done(notify_hwnd: &AtomicIsize, request_id: u64) {
        let raw = notify_hwnd.load(Ordering::Acquire);
        if raw != 0 {
            let _ = unsafe {
                PostMessageW(
                    Some(HWND(raw as *mut c_void)),
                    WM_OVERLAY_OCR_DONE,
                    WPARAM(request_id as usize),
                    LPARAM(0),
                )
            };
        }
    }

    enum OverlayOcrTask {
        OcrAndQr {
            w: u32,
            h: u32,
            bgra: Arc<[u8]>,
            request_id: u64,
            latest_id: Arc<AtomicU64>,
            slot: Arc<Mutex<Option<AsyncOcrResult>>>,
            notify_hwnd: Arc<AtomicIsize>,
        },
        PrivacyRedact {
            w: u32,
            h: u32,
            origin_x: i32,
            origin_y: i32,
            mosaic_mode: MosaicMode,
            intensity: f32,
            bgra: Arc<[u8]>,
            request_id: u64,
            latest_id: Arc<AtomicU64>,
            slot: Arc<Mutex<Option<AsyncOcrResult>>>,
            notify_hwnd: Arc<AtomicIsize>,
        },
    }

    fn execute_overlay_ocr_task(task: OverlayOcrTask) {
        match task {
            OverlayOcrTask::OcrAndQr {
                w,
                h,
                bgra,
                request_id,
                latest_id,
                slot,
                notify_hwnd,
            } => {
                if latest_id.load(Ordering::Acquire) != request_id {
                    return;
                }
                let ext = extract_text_and_qr_shared(w, h, bgra);
                if AsyncOcrCoordinator::complete_request(
                    &latest_id,
                    &slot,
                    request_id,
                    AsyncOcrPayload::OcrAndQr(ext),
                ) {
                    notify_overlay_ocr_done(&notify_hwnd, request_id);
                }
            }
            OverlayOcrTask::PrivacyRedact {
                w,
                h,
                origin_x,
                origin_y,
                mosaic_mode,
                intensity,
                bgra,
                request_id,
                latest_id,
                slot,
                notify_hwnd,
            } => {
                if latest_id.load(Ordering::Acquire) != request_id {
                    return;
                }
                // Words-only WinRT OCR (skips full-image QR decoding to keep privacy redact responsive).
                let words = recognize_words_only_shared(w, h, bgra);
                if latest_id.load(Ordering::Acquire) != request_id {
                    return;
                }
                let (_, anns) =
                    detect_privacy_redactions(&words, origin_x, origin_y, mosaic_mode, intensity);
                if AsyncOcrCoordinator::complete_request(
                    &latest_id,
                    &slot,
                    request_id,
                    AsyncOcrPayload::PrivacyRedact { annotations: anns },
                ) {
                    notify_overlay_ocr_done(&notify_hwnd, request_id);
                }
            }
        }
    }

    fn submit_overlay_ocr_task(task: OverlayOcrTask) -> bool {
        static DISPATCHER: OnceLock<Mutex<Option<mpsc::Sender<OverlayOcrTask>>>> = OnceLock::new();
        let slot = DISPATCHER.get_or_init(|| Mutex::new(None));

        let spawn_sender = || -> Option<mpsc::Sender<OverlayOcrTask>> {
            let (tx, rx) = mpsc::channel::<OverlayOcrTask>();
            std::thread::Builder::new()
                .name("dland-ocr-dispatch".to_string())
                .spawn(move || {
                    while let Ok(job) = rx.recv() {
                        execute_overlay_ocr_task(job);
                    }
                })
                .ok()?;
            Some(tx)
        };

        let tx = {
            let Ok(mut guard) = slot.lock() else {
                return false;
            };
            if let Some(existing) = guard.as_ref() {
                existing.clone()
            } else if let Some(fresh) = spawn_sender() {
                *guard = Some(fresh.clone());
                fresh
            } else {
                return false;
            }
        };

        match tx.send(task) {
            Ok(()) => true,
            Err(send_err) => {
                let Ok(mut guard) = slot.lock() else {
                    return false;
                };
                let Some(fresh) = spawn_sender() else {
                    *guard = None;
                    return false;
                };
                *guard = Some(fresh.clone());
                drop(guard);
                fresh.send(send_err.0).is_ok()
            }
        }
    }

    static OVERLAY_CLASS_REGISTERED: OnceLock<bool> = OnceLock::new();

    struct MonitorOverlay {
        hwnd: HWND,
        monitor_desc: MonitorDescriptor,
        frame: CapturedFrame,
        rt: Option<ID2D1HwndRenderTarget>,
        brush: Option<ID2D1SolidColorBrush>,
        base_bitmap: Option<ID2D1Bitmap>,
        mosaic_bitmap: Option<ID2D1Bitmap>,
        mosaic_bgra: Vec<u8>,
        mosaic_sync: MosaicSyncTracker,
        mosaic_rev_built: u64,
        beautify_bitmap: Option<ID2D1Bitmap>,
        beautify_plan: BeautifyPreviewPlan,
    }

    impl MonitorOverlay {
        fn ensure_resources(&mut self, factory: &ID2D1Factory) -> Result<(), CaptureError> {
            if self.rt.is_some() && self.brush.is_some() && self.base_bitmap.is_some() {
                return Ok(());
            }
            let w = self.frame.bounds_px.width.max(1) as u32;
            let h = self.frame.bounds_px.height.max(1) as u32;

            let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX: 96.0,
                dpiY: 96.0,
                ..Default::default()
            };
            let hwnd_props = D2D1_HWND_RENDER_TARGET_PROPERTIES {
                hwnd: self.hwnd,
                pixelSize: D2D_SIZE_U {
                    width: w,
                    height: h,
                },
                presentOptions: D2D1_PRESENT_OPTIONS_NONE,
            };
            let rt = unsafe { factory.CreateHwndRenderTarget(&rt_props, &hwnd_props) }
                .map_err(|e| CaptureError::Overlay(format!("CreateHwndRenderTarget: {e}")))?;
            let brush = unsafe {
                rt.CreateSolidColorBrush(
                    &D2D1_COLOR_F {
                        r: 1.0,
                        g: 1.0,
                        b: 1.0,
                        a: 1.0,
                    },
                    None,
                )
            }
            .map_err(|e| CaptureError::Overlay(format!("CreateSolidColorBrush: {e}")))?;

            let bmp = upload_bgra_bitmap(&rt, w, h, &self.frame.bgra)?;
            self.rt = Some(rt);
            self.brush = Some(brush);
            self.base_bitmap = Some(bmp);
            self.mosaic_bitmap = None;
            self.mosaic_bgra.clear();
            self.mosaic_sync.reset();
            self.mosaic_rev_built = 0;
            self.beautify_bitmap = None;
            self.beautify_plan.reset();
            Ok(())
        }

        fn reset_resources(&mut self) {
            self.mosaic_bitmap = None;
            self.mosaic_bgra.clear();
            self.mosaic_sync.reset();
            self.beautify_bitmap = None;
            self.beautify_plan.reset();
            self.base_bitmap = None;
            self.brush = None;
            self.rt = None;
            self.mosaic_rev_built = 0;
        }

        #[allow(clippy::too_many_arguments)]
        fn sync_beautify_preview(
            &mut self,
            wic: &IWICImagingFactory,
            factory: &ID2D1Factory,
            dwrite: &IDWriteFactory,
            annot_cache: &mut AnnotRenderCache,
            enabled: bool,
            selection: Option<RectI32>,
            doc: &AnnotationDocument,
            doc_revision: u64,
            preset: BeautifyPreset,
            defer_rebuild: bool,
        ) {
            let rt_ref = self.rt.as_ref();
            let frame = &self.frame;
            let frame_origin = (frame.bounds_px.x, frame.bounds_px.y);
            sync_beautify_preview_with(
                &mut self.beautify_plan,
                &mut self.beautify_bitmap,
                enabled,
                selection,
                frame_origin,
                doc_revision,
                preset,
                defer_rebuild,
                rt_ref.is_some(),
                |sel_rect| {
                    let cropped = frame.crop(sel_rect)?;
                    let w = cropped.bounds_px.width.max(1) as u32;
                    let h = cropped.bounds_px.height.max(1) as u32;
                    let origin = (cropped.bounds_px.x, cropped.bounds_px.y);
                    let flattened = flatten_annotations_d2d_wic_with_context(
                        wic,
                        factory,
                        dwrite,
                        annot_cache,
                        &cropped.bgra,
                        w,
                        h,
                        origin,
                        doc.items(),
                    );
                    Some((cropped.bounds_px, w, h, flattened))
                },
                apply_beautify_frame,
                |bw, bh, framed| {
                    let rt = rt_ref
                        .ok_or_else(|| CaptureError::Overlay("missing render target".into()))?;
                    upload_bgra_bitmap(rt, bw, bh, framed)
                },
            );
        }

        fn sync_mosaic_bitmap(
            &mut self,
            doc: &AnnotationDocument,
            preview_mosaic: Option<&Annotation>,
            revision: u64,
        ) {
            let has_mosaic = preview_mosaic.is_some()
                || doc
                    .items()
                    .iter()
                    .any(|a| matches!(a.kind, AnnotationKind::Mosaic { .. }));
            if !has_mosaic {
                self.mosaic_bitmap = None;
                self.mosaic_bgra.clear();
                self.mosaic_sync.reset();
                self.mosaic_rev_built = revision;
                return;
            }
            if self.mosaic_rev_built == revision && self.mosaic_bitmap.is_some() {
                return;
            }
            let Some(rt) = &self.rt else {
                return;
            };
            let w = self.frame.bounds_px.width.max(1) as u32;
            let h = self.frame.bounds_px.height.max(1) as u32;
            let expected = (w as usize)
                .checked_mul(h as usize)
                .and_then(|n| n.checked_mul(4))
                .unwrap_or(0);
            if expected == 0 || self.frame.bgra.len() < expected {
                return;
            }
            let combined: Vec<Annotation>;
            let items: &[Annotation] = if let Some(prev) = preview_mosaic {
                let mut v = Vec::with_capacity(doc.items().len() + 1);
                v.extend_from_slice(doc.items());
                v.push(prev.clone());
                combined = v;
                &combined
            } else {
                doc.items()
            };
            let origin = (self.frame.bounds_px.x, self.frame.bounds_px.y);
            let cur_bounds = mosaic_annotations_bounds(w, h, origin, items);

            if let Some(bmp) = &self.mosaic_bitmap
                && self.mosaic_bgra.len() == expected
            {
                let dirty = self
                    .mosaic_sync
                    .plan_dirty_rect(w, h, origin, items, cur_bounds);
                let Some(dirty_rect) = dirty else {
                    self.mosaic_sync.commit(cur_bounds, items);
                    self.mosaic_rev_built = revision;
                    return;
                };
                if let Some(clamped) = update_mosaic_annotations_region(
                    &self.frame.bgra,
                    &mut self.mosaic_bgra,
                    w,
                    h,
                    origin,
                    items,
                    dirty_rect,
                ) {
                    if copy_bgra_rect_to_bitmap(bmp, w, h, &self.mosaic_bgra, clamped).is_ok() {
                        self.mosaic_sync.commit(cur_bounds, items);
                        self.mosaic_rev_built = revision;
                        return;
                    }
                } else {
                    self.mosaic_sync.commit(cur_bounds, items);
                    self.mosaic_rev_built = revision;
                    return;
                }
                // Fall back to full upload if CopyFromMemory failed.
                if let Ok(new_bmp) = upload_bgra_bitmap(rt, w, h, &self.mosaic_bgra) {
                    self.mosaic_bitmap = Some(new_bmp);
                    self.mosaic_sync.commit(cur_bounds, items);
                    self.mosaic_rev_built = revision;
                }
                return;
            }

            // First upload or recovery after Direct2D target recreation: initialize reusable buffer.
            self.mosaic_bgra.resize(expected, 0);
            self.mosaic_bgra
                .copy_from_slice(&self.frame.bgra[..expected]);
            if let Some(bounds) = cur_bounds {
                update_mosaic_annotations_region(
                    &self.frame.bgra,
                    &mut self.mosaic_bgra,
                    w,
                    h,
                    origin,
                    items,
                    bounds,
                );
            }
            if let Ok(bmp) = upload_bgra_bitmap(rt, w, h, &self.mosaic_bgra) {
                self.mosaic_bitmap = Some(bmp);
                self.mosaic_sync.commit(cur_bounds, items);
                self.mosaic_rev_built = revision;
            }
        }
    }

    fn copy_bgra_rect_to_bitmap(
        bmp: &ID2D1Bitmap,
        width: u32,
        height: u32,
        bgra: &[u8],
        dirty: RectI32,
    ) -> Result<(), CaptureError> {
        let x0 = dirty.x.clamp(0, width as i32) as u32;
        let y0 = dirty.y.clamp(0, height as i32) as u32;
        let x1 = dirty.right().clamp(0, width as i32) as u32;
        let y1 = dirty.bottom().clamp(0, height as i32) as u32;
        if x1 <= x0 || y1 <= y0 {
            return Ok(());
        }
        let pitch = width
            .checked_mul(4)
            .ok_or_else(|| CaptureError::Overlay("bitmap pitch overflow".into()))?;
        let expected = (pitch as usize)
            .checked_mul(height as usize)
            .ok_or_else(|| CaptureError::Overlay("bitmap byte overflow".into()))?;
        if bgra.len() < expected {
            return Err(CaptureError::Overlay("truncated frame bitmap".into()));
        }
        let offset = (y0 as usize) * (pitch as usize) + (x0 as usize) * 4;
        let dst_rect = D2D_RECT_U {
            left: x0,
            top: y0,
            right: x1,
            bottom: y1,
        };
        unsafe { bmp.CopyFromMemory(Some(&dst_rect), bgra.as_ptr().add(offset).cast(), pitch) }
            .map_err(|e| CaptureError::Overlay(format!("CopyFromMemory: {e}")))
    }

    fn upload_bgra_bitmap(
        rt: &ID2D1HwndRenderTarget,
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> Result<ID2D1Bitmap, CaptureError> {
        let props = D2D1_BITMAP_PROPERTIES {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: 96.0,
            dpiY: 96.0,
        };
        let pitch = width
            .checked_mul(4)
            .ok_or_else(|| CaptureError::Overlay("bitmap pitch overflow".into()))?;
        let expected = (pitch as usize)
            .checked_mul(height as usize)
            .ok_or_else(|| CaptureError::Overlay("bitmap byte overflow".into()))?;
        if bgra.len() < expected {
            return Err(CaptureError::Overlay("truncated frame bitmap".into()));
        }
        let base_rt: ID2D1RenderTarget = rt
            .cast()
            .map_err(|e| CaptureError::Overlay(format!("cast ID2D1RenderTarget: {e}")))?;
        unsafe {
            base_rt.CreateBitmap(
                D2D_SIZE_U { width, height },
                Some(bgra.as_ptr().cast()),
                pitch,
                &props,
            )
        }
        .map_err(|e| CaptureError::Overlay(format!("CreateBitmap: {e}")))
    }

    struct OverlayFormats {
        ui: IDWriteTextFormat,
        icon: IDWriteTextFormat,
        mono: IDWriteTextFormat,
    }

    impl OverlayFormats {
        fn new(dwrite: &IDWriteFactory) -> Result<Self, CaptureError> {
            let mk = |family, weight, size, align| -> Result<IDWriteTextFormat, CaptureError> {
                let fmt = unsafe {
                    dwrite.CreateTextFormat(
                        family,
                        None,
                        weight,
                        DWRITE_FONT_STYLE_NORMAL,
                        DWRITE_FONT_STRETCH_NORMAL,
                        size,
                        w!("zh-CN"),
                    )
                }
                .map_err(|e| CaptureError::Overlay(format!("CreateTextFormat: {e}")))?;
                unsafe {
                    let _ = fmt.SetTextAlignment(align);
                    let _ = fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                    let _ = fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
                }
                Ok(fmt)
            };
            Ok(Self {
                ui: mk(
                    w!("Segoe UI"),
                    DWRITE_FONT_WEIGHT_SEMI_BOLD,
                    12.0,
                    DWRITE_TEXT_ALIGNMENT_LEADING,
                )?,
                icon: mk(
                    w!("Segoe UI Symbol"),
                    DWRITE_FONT_WEIGHT_SEMI_BOLD,
                    15.0,
                    DWRITE_TEXT_ALIGNMENT_CENTER,
                )?,
                mono: mk(
                    w!("Consolas"),
                    DWRITE_FONT_WEIGHT_NORMAL,
                    11.5,
                    DWRITE_TEXT_ALIGNMENT_LEADING,
                )?,
            })
        }
    }

    /// Holds the full stitched long screenshot in CPU RAM and uploads only the currently
    /// visible viewport slice to Direct2D so GPU memory stays bounded even at 16,384 px tall.
    struct StitchedCanvasBuffer {
        width: u32,
        height: u32,
        bgra: Vec<u8>,
        was_hdr_tonemapped: bool,
        viewport_bitmap: Option<ID2D1Bitmap>,
        viewport_base_bgra: Vec<u8>,
        viewport_bgra: Vec<u8>,
        viewport_bgra_scroll_y: i32,
        mosaic_sync: MosaicSyncTracker,
        cached_scroll_y: i32,
        cached_mosaic_rev: u64,
        cached_dims: (u32, u32),
    }

    impl StitchedCanvasBuffer {
        fn new(width: u32, height: u32, bgra: Vec<u8>, was_hdr_tonemapped: bool) -> Self {
            Self {
                width,
                height,
                bgra,
                was_hdr_tonemapped,
                viewport_bitmap: None,
                viewport_base_bgra: Vec::new(),
                viewport_bgra: Vec::new(),
                viewport_bgra_scroll_y: i32::MIN,
                mosaic_sync: MosaicSyncTracker::default(),
                cached_scroll_y: i32::MIN,
                cached_mosaic_rev: 0,
                cached_dims: (0, 0),
            }
        }

        fn reset_bitmap(&mut self) {
            self.viewport_bitmap = None;
            self.viewport_bgra_scroll_y = i32::MIN;
            self.mosaic_sync.reset();
            self.cached_scroll_y = i32::MIN;
            self.cached_mosaic_rev = 0;
            self.cached_dims = (0, 0);
        }

        fn sync_viewport_bitmap(
            &mut self,
            rt: &ID2D1HwndRenderTarget,
            sr: StitchedReviewState,
            doc: &AnnotationDocument,
            preview_mosaic: Option<&Annotation>,
            mosaic_rev: u64,
        ) {
            let iw = self.width as usize;
            let ih = self.height as usize;
            let vis = sr.visible_image_rect();
            let vw = (vis.width.max(1) as u32).min(self.width);
            let vh = (vis.height.max(1) as u32).min(self.height);
            if iw == 0 || ih == 0 || vw == 0 || vh == 0 {
                return;
            }
            let Some(src_expected) = iw.checked_mul(ih).and_then(|n| n.checked_mul(4)) else {
                return;
            };
            if self.bgra.len() < src_expected {
                return;
            }
            let Some(expected) = (vw as usize)
                .checked_mul(vh as usize)
                .and_then(|n| n.checked_mul(4))
            else {
                return;
            };
            let Some(pitch) = vw.checked_mul(4) else {
                return;
            };

            let max_sy = ih.saturating_sub(vh as usize);
            let sy_usize = (vis.y.max(0) as usize).min(max_sy);
            let sy = sy_usize as i32;

            if self.viewport_bitmap.is_some()
                && self.cached_scroll_y == sy
                && self.cached_mosaic_rev == mosaic_rev
                && self.cached_dims == (vw, vh)
            {
                return;
            }

            let combined_items: Option<Vec<Annotation>> = preview_mosaic.map(|prev| {
                let mut items = Vec::with_capacity(doc.items().len() + 1);
                items.extend_from_slice(doc.items());
                items.push(prev.clone());
                items
            });
            let items_ref = combined_items.as_deref().unwrap_or_else(|| doc.items());
            let origin = (0, sy);
            let cur_bounds = mosaic_annotations_bounds(vw, vh, origin, items_ref);

            let src_stride = iw * 4;
            let dst_stride = pitch as usize;
            let base_slice: &[u8] = if vw == self.width {
                let start = sy_usize * src_stride;
                &self.bgra[start..start + expected]
            } else {
                self.viewport_base_bgra.resize(expected, 0);
                for row in 0..(vh as usize) {
                    let src_off = (sy_usize + row) * src_stride;
                    let dst_off = row * dst_stride;
                    self.viewport_base_bgra[dst_off..dst_off + dst_stride]
                        .copy_from_slice(&self.bgra[src_off..src_off + dst_stride]);
                }
                &self.viewport_base_bgra[..expected]
            };

            // Incremental dirty-rect update when scroll_y and viewport dimensions are unchanged.
            if let Some(bmp) = &self.viewport_bitmap
                && self.cached_dims == (vw, vh)
                && self.cached_scroll_y == sy
            {
                let dirty = self
                    .mosaic_sync
                    .plan_dirty_rect(vw, vh, origin, items_ref, cur_bounds);
                let Some(dirty_rect) = dirty else {
                    if cur_bounds.is_none() {
                        self.mosaic_sync.reset();
                    } else {
                        self.mosaic_sync.commit(cur_bounds, items_ref);
                    }
                    self.cached_mosaic_rev = mosaic_rev;
                    return;
                };

                if cur_bounds.is_none() {
                    // Last visible mosaic was removed/undone: restore old bounds from base_slice.
                    if copy_bgra_rect_to_bitmap(bmp, vw, vh, base_slice, dirty_rect).is_ok() {
                        self.mosaic_sync.reset();
                        self.viewport_bgra_scroll_y = i32::MIN;
                        self.cached_mosaic_rev = mosaic_rev;
                        return;
                    }
                    if let Ok(new_bmp) = upload_bgra_bitmap(rt, vw, vh, base_slice) {
                        self.viewport_bitmap = Some(new_bmp);
                        self.mosaic_sync.reset();
                        self.viewport_bgra_scroll_y = i32::MIN;
                        self.cached_scroll_y = sy;
                        self.cached_mosaic_rev = mosaic_rev;
                        self.cached_dims = (vw, vh);
                    }
                    return;
                }

                if self.viewport_bgra_scroll_y != sy || self.viewport_bgra.len() != expected {
                    self.viewport_bgra.resize(expected, 0);
                    self.viewport_bgra.copy_from_slice(base_slice);
                    self.viewport_bgra_scroll_y = sy;
                }
                if let Some(clamped) = update_mosaic_annotations_region(
                    base_slice,
                    &mut self.viewport_bgra,
                    vw,
                    vh,
                    origin,
                    items_ref,
                    dirty_rect,
                ) {
                    if copy_bgra_rect_to_bitmap(bmp, vw, vh, &self.viewport_bgra, clamped).is_ok() {
                        self.mosaic_sync.commit(cur_bounds, items_ref);
                        self.cached_mosaic_rev = mosaic_rev;
                        return;
                    }
                } else {
                    self.mosaic_sync.commit(cur_bounds, items_ref);
                    self.cached_mosaic_rev = mosaic_rev;
                    return;
                }
                // Fall back to full upload if CopyFromMemory failed.
                if let Ok(new_bmp) = upload_bgra_bitmap(rt, vw, vh, &self.viewport_bgra) {
                    self.viewport_bitmap = Some(new_bmp);
                    self.mosaic_sync.commit(cur_bounds, items_ref);
                    self.cached_scroll_y = sy;
                    self.cached_mosaic_rev = mosaic_rev;
                    self.cached_dims = (vw, vh);
                }
                return;
            }

            // Scroll changed, dimensions changed, or first upload / recovery after reset_bitmap.
            let full_dst = D2D_RECT_U {
                left: 0,
                top: 0,
                right: vw,
                bottom: vh,
            };
            let Some(bounds) = cur_bounds else {
                // No mosaic intersects this viewport: upload base_slice directly without touching viewport_bgra.
                if let Some(bmp) = &self.viewport_bitmap
                    && self.cached_dims == (vw, vh)
                    && unsafe {
                        bmp.CopyFromMemory(Some(&full_dst), base_slice.as_ptr().cast(), pitch)
                    }
                    .is_ok()
                {
                    self.cached_scroll_y = sy;
                    self.cached_mosaic_rev = mosaic_rev;
                    self.viewport_bgra_scroll_y = i32::MIN;
                    self.mosaic_sync.reset();
                    return;
                }
                if let Ok(bmp) = upload_bgra_bitmap(rt, vw, vh, base_slice) {
                    self.viewport_bitmap = Some(bmp);
                    self.cached_scroll_y = sy;
                    self.cached_mosaic_rev = mosaic_rev;
                    self.cached_dims = (vw, vh);
                    self.viewport_bgra_scroll_y = i32::MIN;
                    self.mosaic_sync.reset();
                }
                return;
            };

            self.viewport_bgra.resize(expected, 0);
            self.viewport_bgra.copy_from_slice(base_slice);
            update_mosaic_annotations_region(
                base_slice,
                &mut self.viewport_bgra,
                vw,
                vh,
                origin,
                items_ref,
                bounds,
            );
            if let Some(bmp) = &self.viewport_bitmap
                && self.cached_dims == (vw, vh)
                && unsafe {
                    bmp.CopyFromMemory(Some(&full_dst), self.viewport_bgra.as_ptr().cast(), pitch)
                }
                .is_ok()
            {
                self.cached_scroll_y = sy;
                self.cached_mosaic_rev = mosaic_rev;
                self.viewport_bgra_scroll_y = sy;
                self.mosaic_sync.commit(cur_bounds, items_ref);
                return;
            }
            if let Ok(bmp) = upload_bgra_bitmap(rt, vw, vh, &self.viewport_bgra) {
                self.viewport_bitmap = Some(bmp);
                self.cached_scroll_y = sy;
                self.cached_mosaic_rev = mosaic_rev;
                self.cached_dims = (vw, vh);
                self.viewport_bgra_scroll_y = sy;
                self.mosaic_sync.commit(cur_bounds, items_ref);
            }
        }
    }

    struct OverlaySession {
        wic: IWICImagingFactory,
        factory: ID2D1Factory,
        dwrite: IDWriteFactory,
        formats: OverlayFormats,
        annot_cache: AnnotRenderCache,
        monitors: Vec<MonitorOverlay>,
        snap_engine: WindowSnapEngine,
        interaction: OverlayInteractionState,
        stitched_canvas: Option<StitchedCanvasBuffer>,
        async_ocr: AsyncOcrCoordinator,
        ocr_notify_hwnd: Arc<AtomicIsize>,

        finished: bool,
        outcome: ScreenshotOutcome,
    }

    #[derive(Default)]
    struct OverlayPostActions {
        invalidation: InvalidationScope,
        set_capture_hwnd: Option<HWND>,
        release_capture: bool,
        update_ime_hwnd: Option<HWND>,
        run_scroll_capture: Option<RectI32>,
        run_save_as: bool,
        arm_toast_timer: bool,
        wake_exit: bool,
    }

    struct WindowBinding {
        session: Rc<RefCell<OverlaySession>>,
        monitor_idx: usize,
    }

    impl OverlaySession {
        fn set_toast(&mut self, msg: impl Into<String>, out: &mut OverlayPostActions) {
            let cmd = self.interaction.set_toast(msg);
            if cmd.arm_toast_timer {
                out.arm_toast_timer = true;
            }
            out.invalidation = out.invalidation.merge(cmd.invalidation);
        }

        fn apply_command(&mut self, cmd: OverlayCommand, hwnd: HWND, out: &mut OverlayPostActions) {
            out.invalidation = out.invalidation.merge(cmd.invalidation);
            if cmd.set_capture {
                out.set_capture_hwnd = Some(hwnd);
            }
            if cmd.release_capture {
                out.release_capture = true;
            }
            if cmd.update_ime {
                out.update_ime_hwnd = Some(hwnd);
            }
            if cmd.arm_toast_timer {
                out.arm_toast_timer = true;
            }
            if let Some(effect) = cmd.effect {
                match effect {
                    OverlayEffect::FinishCapture {
                        save_to_disk,
                        save_as,
                        pin_mode,
                    } => {
                        if save_as && !pin_mode {
                            self.interaction.commit_text_edit();
                            if self.interaction.stitched_review.is_some()
                                || self.interaction.selection.is_some()
                            {
                                out.run_save_as = true;
                            }
                        } else {
                            self.finish_capture(save_to_disk, None, pin_mode, out);
                        }
                    }
                    OverlayEffect::RunOcrAndQr => self.run_ocr_and_qr(out),
                    OverlayEffect::RunPrivacyRedact => self.run_privacy_redact(out),
                    OverlayEffect::CopyColorAtCursor => self.copy_color_at_cursor(out),
                    OverlayEffect::RunScrollCapture(rect) => {
                        self.async_ocr.cancel();
                        out.run_scroll_capture = Some(rect);
                    }
                    OverlayEffect::CancelSession => self.cancel_session(out),
                }
            }
        }

        fn clear_all_beautify_caches(&mut self) {
            for mon in &mut self.monitors {
                mon.beautify_plan.reset();
            }
        }

        fn copy_color_at_cursor(&mut self, out: &mut OverlayPostActions) {
            let Some(mon) = self.monitors.get(self.interaction.active_monitor) else {
                return;
            };
            let snap = MagnifierSnapshot::sample(
                &mon.frame,
                self.interaction.cursor_virtual.0,
                self.interaction.cursor_virtual.1,
                self.interaction.color_format,
            );
            let copied = copy_text_to_clipboard(Some(mon.hwnd), &snap.formatted_color).is_ok();
            self.clear_all_beautify_caches();
            self.async_ocr.cancel();
            self.ocr_notify_hwnd.store(0, Ordering::Release);
            self.interaction.state = ScreenshotSessionState::Completed;
            self.outcome = ScreenshotOutcome::ColorCopied {
                color: snap.center_color,
                text: snap.formatted_color,
                copied,
            };
            self.finished = true;
            out.wake_exit = true;
        }

        fn finish_capture(
            &mut self,
            save_to_disk: bool,
            save_as_target: Option<(PathBuf, ScreenshotFormat)>,
            pin_mode: bool,
            out: &mut OverlayPostActions,
        ) {
            self.interaction.commit_text_edit();
            let active_idx = self.interaction.active_monitor;
            if active_idx >= self.monitors.len() {
                self.cancel_session(out);
                return;
            }
            if let (Some(sr), Some(canvas)) =
                (self.interaction.stitched_review, &self.stitched_canvas)
            {
                let owner_hwnd = self.monitors[active_idx].hwnd;
                let mut w = canvas.width.max(1);
                let mut h = canvas.height.max(1);
                let was_hdr_tonemapped = canvas.was_hdr_tonemapped;
                let mut final_bgra = flatten_annotations_d2d_wic_with_context(
                    &self.wic,
                    &self.factory,
                    &self.dwrite,
                    &mut self.annot_cache,
                    canvas.bgra.as_slice(),
                    w,
                    h,
                    (0, 0),
                    self.interaction.doc.items(),
                );
                let mut raw_unbeautified: Option<(u32, u32, Vec<u8>)> = None;
                if self.interaction.beautify_enabled {
                    if pin_mode {
                        raw_unbeautified = Some((w, h, final_bgra.clone()));
                    }
                    let (bw, bh, framed) = apply_beautify_frame(
                        w,
                        h,
                        &final_bgra,
                        &BeautifyOptions {
                            preset: self.interaction.beautify_preset,
                            ..Default::default()
                        },
                    );
                    w = bw;
                    h = bh;
                    final_bgra = framed;
                }
                self.export_and_complete(
                    owner_hwnd,
                    sr.origin_selection,
                    w,
                    h,
                    final_bgra,
                    raw_unbeautified,
                    was_hdr_tonemapped,
                    save_to_disk,
                    save_as_target,
                    pin_mode,
                    out,
                );
                return;
            }

            let Some(sel) = self.interaction.selection else {
                self.cancel_session(out);
                return;
            };
            let beautify_enabled = self.interaction.beautify_enabled;
            let key = BeautifyPreviewKey {
                selection: sel.rect,
                doc_revision: self.interaction.doc_revision,
                preset: self.interaction.beautify_preset,
            };
            let doc_items = self.interaction.doc.items();
            let wic = &self.wic;
            let factory = &self.factory;
            let dwrite = &self.dwrite;
            let annot_cache = &mut self.annot_cache;
            let mon = &mut self.monitors[active_idx];
            let owner_hwnd = mon.hwnd;
            let was_hdr_tonemapped = mon.frame.was_hdr_tonemapped;
            let Some(resolved) = resolve_beautify_export_with(
                &mut mon.beautify_plan,
                beautify_enabled,
                key,
                pin_mode,
                || {
                    let cropped = mon.frame.crop(sel.rect)?;
                    let cw = cropped.bounds_px.width.max(1) as u32;
                    let ch = cropped.bounds_px.height.max(1) as u32;
                    let orig = (cropped.bounds_px.x, cropped.bounds_px.y);
                    let flat = flatten_annotations_d2d_wic_with_context(
                        wic,
                        factory,
                        dwrite,
                        annot_cache,
                        &cropped.bgra,
                        cw,
                        ch,
                        orig,
                        doc_items,
                    );
                    Some((cropped.bounds_px, cw, ch, flat))
                },
                apply_beautify_frame,
            ) else {
                self.cancel_session(out);
                return;
            };

            self.export_and_complete(
                owner_hwnd,
                resolved.selection_px,
                resolved.width,
                resolved.height,
                resolved.bgra,
                resolved.raw_unbeautified,
                was_hdr_tonemapped,
                save_to_disk,
                save_as_target,
                pin_mode,
                out,
            );
        }

        #[allow(clippy::too_many_arguments)]
        fn export_and_complete(
            &mut self,
            _owner_hwnd: HWND,
            selection_px: RectI32,
            w: u32,
            h: u32,
            bgra: Vec<u8>,
            raw_unbeautified: Option<(u32, u32, Vec<u8>)>,
            was_hdr_tonemapped: bool,
            save_to_disk: bool,
            save_as_target: Option<(PathBuf, ScreenshotFormat)>,
            pin_mode: bool,
            out: &mut OverlayPostActions,
        ) {
            let save_as = save_as_target.is_some();
            let (copy_attempted, save_attempted) = resolve_interactive_export_flags(
                save_to_disk,
                save_as,
                pin_mode,
                self.interaction.config.auto_copy_on_finish,
                self.interaction.config.auto_save_on_finish,
            );

            // Hand off the flattened BGRA frame immediately without blocking the overlay exit
            // on WIC encoding, CF_DIBV5 preparation, thumbnail downscaling, or disk I/O.
            let result = Box::new(CaptureResult {
                selection_px,
                width: w,
                height: h,
                bgra: Arc::new(bgra),
                png_bytes: Vec::new(),
                saved_path: None,
                save_attempted,
                save_failed: false,
                drag_file_path: None,
                copy_attempted,
                copied_to_clipboard: false,
                was_hdr_tonemapped,
                thumbnail_w: 0,
                thumbnail_h: 0,
                thumbnail_bgra: Vec::new(),
                updated_tool_styles: self.interaction.config.tool_styles.clone(),
                export_pending: true,
                save_as_target,
            });
            let raw_unbeautified_shared =
                raw_unbeautified.map(|(rw, rh, buf)| (rw, rh, Arc::new(buf)));

            self.clear_all_beautify_caches();
            self.async_ocr.cancel();
            self.ocr_notify_hwnd.store(0, Ordering::Release);
            self.interaction.state = ScreenshotSessionState::Completed;
            self.outcome = if pin_mode {
                ScreenshotOutcome::Pinned {
                    result,
                    raw_unbeautified: raw_unbeautified_shared,
                    beautified: self.interaction.beautify_enabled,
                    beautify_preset: self.interaction.beautify_preset,
                }
            } else {
                ScreenshotOutcome::Completed(result)
            };
            self.finished = true;
            out.wake_exit = true;
        }

        fn run_ocr_and_qr(&mut self, out: &mut OverlayPostActions) {
            self.interaction.commit_text_edit();
            let (w, h, flattened) = if let Some(canvas) = &self.stitched_canvas {
                let cw = canvas.width.max(1);
                let ch = canvas.height.max(1);
                let flat = flatten_annotations_d2d_wic_with_context(
                    &self.wic,
                    &self.factory,
                    &self.dwrite,
                    &mut self.annot_cache,
                    &canvas.bgra,
                    cw,
                    ch,
                    (0, 0),
                    self.interaction.doc.items(),
                );
                (cw, ch, flat)
            } else {
                let Some(sel) = self.interaction.selection else {
                    return;
                };
                let Some(mon) = self.monitors.get(self.interaction.active_monitor) else {
                    return;
                };
                let Some(cropped) = mon.frame.crop(sel.rect) else {
                    return;
                };
                let cw = cropped.bounds_px.width.max(1) as u32;
                let ch = cropped.bounds_px.height.max(1) as u32;
                let origin = (cropped.bounds_px.x, cropped.bounds_px.y);
                let flat = flatten_annotations_d2d_wic_with_context(
                    &self.wic,
                    &self.factory,
                    &self.dwrite,
                    &mut self.annot_cache,
                    &cropped.bgra,
                    cw,
                    ch,
                    origin,
                    self.interaction.doc.items(),
                );
                (cw, ch, flat)
            };
            let bgra: Arc<[u8]> = Arc::from(flattened);

            let msg = self
                .interaction
                .ocr_in_progress_toast(AsyncOcrKind::OcrAndQr);
            self.set_toast(msg, out);

            let (request_id, latest_id, slot) =
                self.async_ocr.begin_request(AsyncOcrKind::OcrAndQr);
            let notify_hwnd = Arc::clone(&self.ocr_notify_hwnd);
            if !submit_overlay_ocr_task(OverlayOcrTask::OcrAndQr {
                w,
                h,
                bgra,
                request_id,
                latest_id,
                slot,
                notify_hwnd,
            }) {
                self.async_ocr.cancel();
            }
        }

        fn run_privacy_redact(&mut self, out: &mut OverlayPostActions) {
            self.interaction.commit_text_edit();
            let (w, h, origin_x, origin_y, bgra): (u32, u32, i32, i32, Arc<[u8]>) =
                if let Some(canvas) = &self.stitched_canvas {
                    (
                        canvas.width.max(1),
                        canvas.height.max(1),
                        0,
                        0,
                        Arc::from(canvas.bgra.as_slice()),
                    )
                } else {
                    let Some(sel) = self.interaction.selection else {
                        return;
                    };
                    let Some(mon) = self.monitors.get(self.interaction.active_monitor) else {
                        return;
                    };
                    let Some(cropped) = mon.frame.crop(sel.rect) else {
                        return;
                    };
                    (
                        cropped.bounds_px.width.max(1) as u32,
                        cropped.bounds_px.height.max(1) as u32,
                        cropped.bounds_px.x,
                        cropped.bounds_px.y,
                        Arc::from(cropped.bgra),
                    )
                };
            let mosaic_mode = self.interaction.mosaic_mode;
            let intensity = (self.interaction.style.stroke_width * 3.5).clamp(10.0, 24.0);

            let msg = self
                .interaction
                .ocr_in_progress_toast(AsyncOcrKind::PrivacyRedact);
            self.set_toast(msg, out);

            let (request_id, latest_id, slot) =
                self.async_ocr.begin_request(AsyncOcrKind::PrivacyRedact);
            let notify_hwnd = Arc::clone(&self.ocr_notify_hwnd);
            if !submit_overlay_ocr_task(OverlayOcrTask::PrivacyRedact {
                w,
                h,
                origin_x,
                origin_y,
                mosaic_mode,
                intensity,
                bgra,
                request_id,
                latest_id,
                slot,
                notify_hwnd,
            }) {
                self.async_ocr.cancel();
            }
        }

        fn handle_async_ocr_done(&mut self, out: &mut OverlayPostActions) {
            if self.finished {
                return;
            }
            let Some(payload) = self.async_ocr.take_ready_result() else {
                return;
            };
            match self.interaction.apply_async_ocr_payload(payload) {
                AsyncOcrApplyOutcome::CompleteOcr { text, qr_count } => {
                    let owner = self
                        .monitors
                        .get(self.interaction.active_monitor)
                        .map(|m| m.hwnd);
                    let copied = copy_text_to_clipboard(owner, &text).is_ok();
                    self.ocr_notify_hwnd.store(0, Ordering::Release);
                    self.outcome = ScreenshotOutcome::OcrExtracted {
                        text,
                        qr_count,
                        copied,
                    };
                    self.finished = true;
                    out.wake_exit = true;
                }
                AsyncOcrApplyOutcome::StayInOverlay { cmd, .. } => {
                    if cmd.arm_toast_timer {
                        out.arm_toast_timer = true;
                    }
                    out.invalidation = out.invalidation.merge(cmd.invalidation);
                }
            }
        }

        fn cancel_session(&mut self, out: &mut OverlayPostActions) {
            self.clear_all_beautify_caches();
            self.async_ocr.cancel();
            self.ocr_notify_hwnd.store(0, Ordering::Release);
            self.interaction.state = ScreenshotSessionState::Cancelled;
            self.outcome = ScreenshotOutcome::Cancelled;
            self.finished = true;
            out.wake_exit = true;
        }

        fn render_monitor(&mut self, mon_idx: usize) -> bool {
            let preview_annot = if mon_idx == self.interaction.active_monitor {
                self.interaction.build_preview_annotation(is_shift_down())
            } else {
                None
            };
            let live_brush_mosaic = preview_annot.as_ref().filter(|p| {
                matches!(
                    p.kind,
                    AnnotationKind::Mosaic {
                        shape: dland_core::annotation::MosaicShape::Brush(_),
                        ..
                    }
                )
            });
            let is_interactive_drag = matches!(
                self.interaction.drag,
                DragMode::ResizingSelection { .. }
                    | DragMode::MovingAnnotation { .. }
                    | DragMode::ResizingAnnotation { .. }
            );

            let Some(mon) = self.monitors.get_mut(mon_idx) else {
                return false;
            };
            if mon.ensure_resources(&self.factory).is_err() {
                return false;
            }
            if mon_idx == self.interaction.active_monitor {
                if let (Some(sr), Some(canvas), Some(rt)) = (
                    self.interaction.stitched_review,
                    &mut self.stitched_canvas,
                    &mon.rt,
                ) {
                    canvas.sync_viewport_bitmap(
                        rt,
                        sr,
                        &self.interaction.doc,
                        live_brush_mosaic,
                        self.interaction.mosaic_revision,
                    );
                    mon.sync_beautify_preview(
                        &self.wic,
                        &self.factory,
                        &self.dwrite,
                        &mut self.annot_cache,
                        false,
                        None,
                        &self.interaction.doc,
                        self.interaction.doc_revision,
                        self.interaction.beautify_preset,
                        is_interactive_drag,
                    );
                } else {
                    mon.sync_mosaic_bitmap(
                        &self.interaction.doc,
                        live_brush_mosaic,
                        self.interaction.mosaic_revision,
                    );
                    mon.sync_beautify_preview(
                        &self.wic,
                        &self.factory,
                        &self.dwrite,
                        &mut self.annot_cache,
                        self.interaction.beautify_enabled
                            && self.interaction.state == ScreenshotSessionState::Annotating,
                        self.interaction.selection.map(|s| s.rect),
                        &self.interaction.doc,
                        self.interaction.doc_revision,
                        self.interaction.beautify_preset,
                        is_interactive_drag,
                    );
                }
            } else {
                mon.beautify_bitmap = None;
                mon.beautify_plan.reset();
            }

            let bounds = mon.frame.bounds_px;
            let ox = bounds.x as f32;
            let oy = bounds.y as f32;
            let mw = bounds.width as f32;
            let mh = bounds.height as f32;

            let toolbar_rects = self.interaction.compute_toolbar_rects(mon_idx);
            let subbar_pills = toolbar_rects
                .and_then(|(_, sub)| sub)
                .map(|sub| self.interaction.subbar_pills(sub))
                .unwrap_or_default();
            let subbar_style = self.interaction.subbar_display_style();
            let magnifier = if mon_idx == self.interaction.active_monitor
                && (self.interaction.state == ScreenshotSessionState::Selecting
                    || matches!(
                        self.interaction.drag,
                        DragMode::SelectingNew { .. } | DragMode::ResizingSelection { .. }
                    )) {
                Some(MagnifierSnapshot::sample(
                    &self.monitors[mon_idx].frame,
                    self.interaction.cursor_virtual.0,
                    self.interaction.cursor_virtual.1,
                    self.interaction.color_format,
                ))
            } else {
                None
            };

            let mon = &self.monitors[mon_idx];
            let (Some(rt), Some(brush), Some(base_bmp)) = (&mon.rt, &mon.brush, &mon.base_bitmap)
            else {
                return false;
            };
            let Ok(base_rt) = rt.cast::<ID2D1RenderTarget>() else {
                return false;
            };

            let full_rect = D2D_RECT_F {
                left: 0.0,
                top: 0.0,
                right: mw,
                bottom: mh,
            };

            unsafe { base_rt.BeginDraw() };

            // 1. Frozen desktop background (with non-destructive mosaic bitmap if active)
            let active_bmp = mon.mosaic_bitmap.as_ref().unwrap_or(base_bmp);
            unsafe {
                base_rt.DrawBitmap(
                    base_bmp,
                    Some(&full_rect),
                    1.0,
                    D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                    None,
                );
            }

            let scrim = to_color_f(Rgba::rgba(0, 0, 0, 118), 1.0);
            let sel_local = if mon_idx == self.interaction.active_monitor {
                self.interaction.selection.map(|s| {
                    RectI32::new(
                        s.rect.x - bounds.x,
                        s.rect.y - bounds.y,
                        s.rect.width,
                        s.rect.height,
                    )
                })
            } else {
                None
            };

            if let Some(sr) = sel_local {
                let stitched_sr = if mon_idx == self.interaction.active_monitor {
                    self.interaction.stitched_review
                } else {
                    None
                };
                let sel_d2d = rect_to_d2d(sr);
                if let (Some(_), Some(vp_bmp)) = (
                    stitched_sr,
                    self.stitched_canvas
                        .as_ref()
                        .and_then(|c| c.viewport_bitmap.as_ref()),
                ) {
                    // Dim the full desktop behind the scrollable stitched review viewport.
                    unsafe {
                        brush.SetColor(&to_color_f(Rgba::rgba(0, 0, 0, 170), 1.0));
                        base_rt.FillRectangle(&full_rect, brush);
                        base_rt.DrawBitmap(
                            vp_bmp,
                            Some(&sel_d2d),
                            1.0,
                            D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                            None,
                        );
                    }
                } else {
                    // Re-draw mosaiced desktop strictly inside selection rect
                    unsafe {
                        base_rt.DrawBitmap(
                            active_bmp,
                            Some(&sel_d2d),
                            1.0,
                            D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                            Some(&sel_d2d),
                        );
                    }

                    // 4-strip dark scrim outside selection
                    unsafe {
                        brush.SetColor(&scrim);
                        if sr.y > 0 {
                            base_rt.FillRectangle(
                                &D2D_RECT_F {
                                    left: 0.0,
                                    top: 0.0,
                                    right: mw,
                                    bottom: sr.y as f32,
                                },
                                brush,
                            );
                        }
                        if sr.bottom() < bounds.height {
                            base_rt.FillRectangle(
                                &D2D_RECT_F {
                                    left: 0.0,
                                    top: sr.bottom() as f32,
                                    right: mw,
                                    bottom: mh,
                                },
                                brush,
                            );
                        }
                        if sr.x > 0 {
                            base_rt.FillRectangle(
                                &D2D_RECT_F {
                                    left: 0.0,
                                    top: sr.y as f32,
                                    right: sr.x as f32,
                                    bottom: sr.bottom() as f32,
                                },
                                brush,
                            );
                        }
                        if sr.right() < bounds.width {
                            base_rt.FillRectangle(
                                &D2D_RECT_F {
                                    left: sr.right() as f32,
                                    top: sr.y as f32,
                                    right: mw,
                                    bottom: sr.bottom() as f32,
                                },
                                brush,
                            );
                        }
                    }
                }

                let doc_origin = if let Some(review) = stitched_sr {
                    (-(sr.x as f32), (review.scroll_y - sr.y) as f32)
                } else {
                    (ox, oy)
                };

                // 1b. Cached Beautify backdrop preview around the selection when enabled
                let use_beautify_interior = stitched_sr.is_none()
                    && self.interaction.beautify_enabled
                    && mon.beautify_bitmap.is_some()
                    && !is_interactive_drag
                    && live_brush_mosaic.is_none()
                    && self.interaction.text_edit.is_none();
                if stitched_sr.is_none()
                    && self.interaction.beautify_enabled
                    && let (Some(beaut_bmp), Some(beaut_rect)) =
                        (&mon.beautify_bitmap, mon.beautify_plan.draw_rect())
                {
                    let dst = rect_to_d2d(beaut_rect);
                    unsafe {
                        base_rt.DrawBitmap(
                            beaut_bmp,
                            Some(&dst),
                            1.0,
                            D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                            None,
                        );
                    }
                    if !use_beautify_interior {
                        // During active drag / live brush mosaic / inline text edit, keep the
                        // outer beautify frame visible while updating the interior live at 240fps.
                        unsafe {
                            base_rt.DrawBitmap(
                                active_bmp,
                                Some(&sel_d2d),
                                1.0,
                                D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                                Some(&sel_d2d),
                            );
                        }
                    }
                }

                // 2. Clipped non-destructive vector & text annotations inside selection
                unsafe {
                    base_rt.PushAxisAlignedClip(&sel_d2d, Default::default());
                }
                self.annot_cache.prune_stale(self.interaction.doc.items());
                let sel_id = self.interaction.doc.selected_id();
                let editing_text_id = self
                    .interaction
                    .text_edit
                    .as_ref()
                    .and_then(|te| te.editing_id);
                if use_beautify_interior {
                    if let Some(sid) = sel_id
                        && let Some(item) = self.interaction.doc.get(sid)
                    {
                        draw_annotation_selection_chrome(
                            &base_rt,
                            brush,
                            &mut self.annot_cache,
                            doc_origin,
                            item,
                        );
                    }
                } else {
                    for item in self.interaction.doc.items() {
                        if editing_text_id == Some(item.id) {
                            continue;
                        }
                        draw_annotation(
                            &base_rt,
                            &self.factory,
                            &self.dwrite,
                            brush,
                            &mut self.annot_cache,
                            doc_origin,
                            item,
                            sel_id == Some(item.id),
                            true,
                        );
                    }
                }
                if let Some(prev) = &preview_annot {
                    match &prev.kind {
                        AnnotationKind::Mosaic {
                            shape: dland_core::annotation::MosaicShape::Rect(mr),
                            ..
                        } => {
                            let mr_d2d = D2D_RECT_F {
                                left: mr.x as f32 - doc_origin.0,
                                top: mr.y as f32 - doc_origin.1,
                                right: mr.right() as f32 - doc_origin.0,
                                bottom: mr.bottom() as f32 - doc_origin.1,
                            };
                            let dash = self.annot_cache.dashed_stroke();
                            unsafe {
                                brush
                                    .SetColor(&to_color_f(Rgba::rgba(0xFF, 0xFF, 0xFF, 0x55), 1.0));
                                base_rt.FillRectangle(&mr_d2d, brush);
                                brush.SetColor(&to_color_f(Rgba::rgb(0x07, 0xC1, 0x60), 0.95));
                                base_rt.DrawRectangle(&mr_d2d, brush, 1.5, dash);
                            }
                        }
                        AnnotationKind::Mosaic {
                            shape: dland_core::annotation::MosaicShape::Brush(pts),
                            ..
                        } => {
                            if let Some(last) = pts.last() {
                                let radius = brush_radius_px(prev.style.stroke_width) as f32;
                                let ell = windows::Win32::Graphics::Direct2D::D2D1_ELLIPSE {
                                    point: Vector2 {
                                        X: last.x - doc_origin.0,
                                        Y: last.y - doc_origin.1,
                                    },
                                    radiusX: radius,
                                    radiusY: radius,
                                };
                                unsafe {
                                    brush.SetColor(&to_color_f(Rgba::rgb(0x07, 0xC1, 0x60), 0.9));
                                    base_rt.DrawEllipse(&ell, brush, 1.5, None);
                                }
                            }
                        }
                        _ => {
                            draw_annotation(
                                &base_rt,
                                &self.factory,
                                &self.dwrite,
                                brush,
                                &mut self.annot_cache,
                                doc_origin,
                                prev,
                                false,
                                false,
                            );
                        }
                    }
                }
                // Live IME inline text editing preview + multiline underline + caret
                if let Some(te) = &self.interaction.text_edit {
                    let local_pos = PointF32::new(te.pos.x - doc_origin.0, te.pos.y - doc_origin.1);
                    let full_text = te.combined_text();
                    draw_text_annotation(
                        &base_rt,
                        &self.dwrite,
                        brush,
                        &mut self.annot_cache,
                        local_pos,
                        &full_text,
                        &te.style,
                    );
                    let line = te.active_line();
                    let line_h = te.style.font_size.clamp(12.0, 64.0) * 1.32;
                    let line_y = local_pos.y + (line.line_index as f32) * line_h;
                    let prefix_w = if line.committed_prefix.is_empty() {
                        0.0
                    } else {
                        measure_text_block(
                            &self.dwrite,
                            &mut self.annot_cache,
                            line.committed_prefix,
                            &te.style,
                        )
                        .0
                    };
                    let active_line_text = if line.ime_comp.is_empty() {
                        line.committed_prefix.to_string()
                    } else {
                        format!("{}{}", line.committed_prefix, line.ime_comp)
                    };
                    let active_w = if active_line_text.is_empty() {
                        0.0
                    } else {
                        measure_text_block(
                            &self.dwrite,
                            &mut self.annot_cache,
                            &active_line_text,
                            &te.style,
                        )
                        .0
                    };
                    if !line.ime_comp.is_empty() {
                        // Underline active IME composition span on the active line
                        unsafe {
                            brush.SetColor(&to_color_f(te.style.color, 0.9));
                            base_rt.DrawLine(
                                Vector2 {
                                    X: local_pos.x + prefix_w,
                                    Y: line_y + line_h,
                                },
                                Vector2 {
                                    X: local_pos.x + active_w,
                                    Y: line_y + line_h,
                                },
                                brush,
                                1.5,
                                None,
                            );
                        }
                    }
                    // Caret bar at the end of the active line
                    let cx = local_pos.x
                        + if active_line_text.is_empty() {
                            0.0
                        } else {
                            active_w + 1.0
                        };
                    unsafe {
                        brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.95));
                        base_rt.DrawLine(
                            Vector2 { X: cx, Y: line_y },
                            Vector2 {
                                X: cx,
                                Y: line_y + line_h * 0.95,
                            },
                            brush,
                            1.5,
                            None,
                        );
                    }
                } else {
                    self.annot_cache.clear_live_text_cache();
                }
                unsafe {
                    base_rt.PopAxisAlignedClip();
                }

                // 3. Selection border (#07C160 WeChat green) + handles (or stitched scrollbar)
                if let Some(review) = stitched_sr {
                    let green = Rgba::rgb(0x07, 0xC1, 0x60);
                    unsafe {
                        brush.SetColor(&to_color_f(green, 1.0));
                        base_rt.DrawRectangle(&sel_d2d, brush, 1.5, None);
                    }
                    if let Some(thumb) = review.scrollbar_thumb_rect() {
                        let thumb_local = RectI32::new(
                            thumb.x - bounds.x,
                            thumb.y - bounds.y,
                            thumb.width,
                            thumb.height,
                        );
                        let rr = D2D1_ROUNDED_RECT {
                            rect: rect_to_d2d(thumb_local),
                            radiusX: 3.0,
                            radiusY: 3.0,
                        };
                        unsafe {
                            brush.SetColor(&to_color_f(Rgba::rgba(0xFF, 0xFF, 0xFF, 0xB8), 1.0));
                            base_rt.FillRoundedRectangle(&rr, brush);
                        }
                    }
                    let label = if review.max_scroll_y() > 0 {
                        format!(
                            "{} × {} · {}%",
                            review.image_width,
                            review.image_height,
                            review.scroll_percent()
                        )
                    } else {
                        format!("{} × {}", review.image_width, review.image_height)
                    };
                    draw_badge_label(&base_rt, brush, &self.formats.mono, sr, &label);
                } else {
                    draw_selection_chrome(&base_rt, brush, &self.formats.mono, sr);
                }
            } else {
                // Full dark scrim when no selection is locked on this monitor
                unsafe {
                    brush.SetColor(&scrim);
                    base_rt.FillRectangle(&full_rect, brush);
                }
                if mon_idx == self.interaction.active_monitor
                    && let Some(snap) = self.interaction.hovered_snap_rect
                {
                    let sr = RectI32::new(
                        snap.x - bounds.x,
                        snap.y - bounds.y,
                        snap.width,
                        snap.height,
                    );
                    let snap_d2d = rect_to_d2d(sr);
                    unsafe {
                        base_rt.DrawBitmap(
                            base_bmp,
                            Some(&snap_d2d),
                            1.0,
                            D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                            Some(&snap_d2d),
                        );
                        brush.SetColor(&to_color_f(Rgba::rgb(0x07, 0xC1, 0x60), 0.95));
                        base_rt.DrawRectangle(&snap_d2d, brush, 2.0, None);
                    }
                    draw_size_badge(&base_rt, brush, &self.formats.mono, sr);
                }
            }

            // 4. Floating annotation toolbar + style sub-bar
            if let Some((main_bar, sub_bar)) = toolbar_rects {
                draw_toolbar(
                    &base_rt,
                    brush,
                    &self.formats,
                    (ox, oy),
                    mw,
                    main_bar,
                    sub_bar,
                    self.interaction.tool,
                    &subbar_style,
                    &subbar_pills,
                    self.interaction.beautify_enabled,
                    self.interaction.doc.can_undo(),
                    self.interaction.doc.can_redo(),
                    self.interaction.hovered_toolbar_idx,
                    self.interaction.language,
                );
            }

            // 5. 15×15 Pixel Magnifier Loupe
            if let Some(mag) = &magnifier {
                draw_magnifier(
                    &base_rt,
                    brush,
                    &self.formats,
                    mag,
                    bounds,
                    self.interaction.language,
                );
            }

            // 6. Optional inline M3 status toast pill (privacy redact count, beautify preset, OCR miss)
            if mon_idx == self.interaction.active_monitor
                && let Some(toast) = &self.interaction.status_toast
            {
                let tw = ((toast.chars().count() as f32) * 11.0 + 32.0)
                    .clamp(160.0, (mw - 40.0).max(160.0));
                let th = 30.0f32;
                let tx = (mw - tw) * 0.5;
                let ty = 22.0f32;
                let tr = D2D1_ROUNDED_RECT {
                    rect: D2D_RECT_F {
                        left: tx,
                        top: ty,
                        right: tx + tw,
                        bottom: ty + th,
                    },
                    radiusX: 15.0,
                    radiusY: 15.0,
                };
                let wide: Vec<u16> = toast.encode_utf16().collect();
                unsafe {
                    brush.SetColor(&to_color_f(Rgba::rgba(0x16, 0x16, 0x1A, 0xEC), 1.0));
                    base_rt.FillRoundedRectangle(&tr, brush);
                    brush.SetColor(&to_color_f(Rgba::rgba(0x07, 0xC1, 0x60, 0xB8), 1.0));
                    base_rt.DrawRoundedRectangle(&tr, brush, 1.0, None);
                    brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.96));
                    base_rt.DrawText(
                        &wide,
                        &self.formats.ui,
                        &D2D_RECT_F {
                            left: tx + 14.0,
                            top: ty,
                            right: tx + tw - 10.0,
                            bottom: ty + th,
                        },
                        brush,
                        Default::default(),
                        Default::default(),
                    );
                }
            }

            let end_res = unsafe { base_rt.EndDraw(None, None) };
            if let Err(e) = end_res
                && e.code() == D2DERR_RECREATE_TARGET
                && let Some(m) = self.monitors.get_mut(mon_idx)
            {
                m.reset_resources();
                if let Some(canvas) = &mut self.stitched_canvas {
                    canvas.reset_bitmap();
                }
                return true;
            }
            false
        }
    }

    fn rect_to_d2d(r: RectI32) -> D2D_RECT_F {
        D2D_RECT_F {
            left: r.x as f32,
            top: r.y as f32,
            right: r.right() as f32,
            bottom: r.bottom() as f32,
        }
    }

    fn draw_selection_chrome(
        rt: &ID2D1RenderTarget,
        brush: &ID2D1SolidColorBrush,
        mono_fmt: &IDWriteTextFormat,
        sr: RectI32,
    ) {
        let green = Rgba::rgb(0x07, 0xC1, 0x60);
        let r = rect_to_d2d(sr);
        unsafe {
            brush.SetColor(&to_color_f(green, 1.0));
            rt.DrawRectangle(&r, brush, 1.5, None);
        }

        let l = sr.x as f32;
        let t = sr.y as f32;
        let ri = sr.right() as f32;
        let b = sr.bottom() as f32;
        let mx = (l + ri) * 0.5;
        let my = (t + b) * 0.5;
        let handles = [
            (l, t),
            (mx, t),
            (ri, t),
            (ri, my),
            (ri, b),
            (mx, b),
            (l, b),
            (l, my),
        ];
        for (hx, hy) in handles {
            let hr = D2D_RECT_F {
                left: hx - 3.5,
                top: hy - 3.5,
                right: hx + 3.5,
                bottom: hy + 3.5,
            };
            unsafe {
                brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 1.0));
                rt.FillRectangle(&hr, brush);
                brush.SetColor(&to_color_f(green, 1.0));
                rt.DrawRectangle(&hr, brush, 1.25, None);
            }
        }
        draw_size_badge(rt, brush, mono_fmt, sr);
    }

    fn draw_size_badge(
        rt: &ID2D1RenderTarget,
        brush: &ID2D1SolidColorBrush,
        mono_fmt: &IDWriteTextFormat,
        sr: RectI32,
    ) {
        let label = format!("{} × {}", sr.width, sr.height);
        draw_badge_label(rt, brush, mono_fmt, sr, &label);
    }

    fn draw_badge_label(
        rt: &ID2D1RenderTarget,
        brush: &ID2D1SolidColorBrush,
        mono_fmt: &IDWriteTextFormat,
        sr: RectI32,
        label: &str,
    ) {
        let badge_w = (label.len() as f32 * 7.4 + 16.0).max(74.0);
        let badge_h = 22.0;
        let bx = (sr.x as f32).max(6.0);
        let by = if sr.y >= 30 {
            sr.y as f32 - badge_h - 6.0
        } else {
            sr.y as f32 + 6.0
        };
        let rr = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: bx,
                top: by,
                right: bx + badge_w,
                bottom: by + badge_h,
            },
            radiusX: 5.0,
            radiusY: 5.0,
        };
        let wide: Vec<u16> = label.encode_utf16().collect();
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0x16, 0x16, 0x18, 0xDB), 1.0));
            rt.FillRoundedRectangle(&rr, brush);
            brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.95));
            let text_r = D2D_RECT_F {
                left: bx + 8.0,
                top: by,
                right: bx + badge_w - 4.0,
                bottom: by + badge_h,
            };
            rt.DrawText(
                &wide,
                mono_fmt,
                &text_r,
                brush,
                Default::default(),
                Default::default(),
            );
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn draw_toolbar(
        rt: &ID2D1RenderTarget,
        brush: &ID2D1SolidColorBrush,
        formats: &OverlayFormats,
        origin: (f32, f32),
        monitor_w: f32,
        main_bar: RectI32,
        sub_bar: Option<RectI32>,
        active_tool: ScreenshotTool,
        style: &AnnotationStyle,
        subbar_pills: &[SubbarPill],
        beautify_enabled: bool,
        can_undo: bool,
        can_redo: bool,
        hovered_idx: Option<usize>,
        language: UiLanguage,
    ) {
        let shift = |r: RectI32| D2D_RECT_F {
            left: r.x as f32 - origin.0,
            top: r.y as f32 - origin.1,
            right: r.right() as f32 - origin.0,
            bottom: r.bottom() as f32 - origin.1,
        };
        let mb_rr = D2D1_ROUNDED_RECT {
            rect: shift(main_bar),
            radiusX: 9.0,
            radiusY: 9.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0x18, 0x18, 0x1B, 0xEA), 1.0));
            rt.FillRoundedRectangle(&mb_rr, brush);
            brush.SetColor(&to_color_f(Rgba::rgba(255, 255, 255, 42), 1.0));
            rt.DrawRoundedRectangle(&mb_rr, brush, 0.85, None);
        }

        for (i, &(action, glyph)) in TOOLBAR_ITEMS.iter().enumerate() {
            let bx = main_bar.x + TOOLBAR_PAD_X + (i as i32) * (TOOLBAR_BTN_W + TOOLBAR_GAP);
            let by = main_bar.y + TOOLBAR_PAD_Y;
            let br = shift(RectI32::new(bx, by, TOOLBAR_BTN_W, TOOLBAR_BTN_H));
            let is_active = matches!(action, ToolbarAction::Tool(t) if t == active_tool)
                || (action == ToolbarAction::Beautify && beautify_enabled);
            let is_done = action == ToolbarAction::Done;
            let is_disabled = (action == ToolbarAction::Undo && !can_undo)
                || (action == ToolbarAction::Redo && !can_redo);
            let is_hovered = hovered_idx == Some(i) && !is_disabled;

            if is_done {
                let rr = D2D1_ROUNDED_RECT {
                    rect: br,
                    radiusX: 6.0,
                    radiusY: 6.0,
                };
                unsafe {
                    brush.SetColor(&to_color_f(Rgba::rgb(0x07, 0xC1, 0x60), 1.0));
                    rt.FillRoundedRectangle(&rr, brush);
                }
            } else if is_active || is_hovered {
                let rr = D2D1_ROUNDED_RECT {
                    rect: br,
                    radiusX: 6.0,
                    radiusY: 6.0,
                };
                let bg = if is_active {
                    Rgba::rgba(0x07, 0xC1, 0x60, 0x48)
                } else {
                    Rgba::rgba(255, 255, 255, 36)
                };
                unsafe {
                    brush.SetColor(&to_color_f(bg, 1.0));
                    rt.FillRoundedRectangle(&rr, brush);
                }
            }

            let fg = if is_done {
                Rgba::rgb(255, 255, 255)
            } else if is_disabled {
                Rgba::rgba(255, 255, 255, 72)
            } else if is_active {
                Rgba::rgb(0x07, 0xC1, 0x60)
            } else {
                Rgba::rgba(255, 255, 255, 232)
            };
            let wide: Vec<u16> = glyph.encode_utf16().collect();
            unsafe {
                brush.SetColor(&to_color_f(fg, 1.0));
                rt.DrawText(
                    &wide,
                    &formats.icon,
                    &br,
                    brush,
                    D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT,
                    Default::default(),
                );
            }
        }

        if let Some(sub) = sub_bar {
            let sb_rr = D2D1_ROUNDED_RECT {
                rect: shift(sub),
                radiusX: 8.0,
                radiusY: 8.0,
            };
            unsafe {
                brush.SetColor(&to_color_f(Rgba::rgba(0x18, 0x18, 0x1B, 0xE6), 1.0));
                rt.FillRoundedRectangle(&sb_rr, brush);
                brush.SetColor(&to_color_f(Rgba::rgba(255, 255, 255, 38), 1.0));
                rt.DrawRoundedRectangle(&sb_rr, brush, 0.85, None);
            }

            let mut cx = sub.x as f32 - origin.0 + 22.0;
            let cy = sub.y as f32 - origin.1 + sub.height as f32 * 0.5;
            for (idx, &w) in STROKE_PRESETS.iter().enumerate() {
                let dot_r = match idx {
                    0 => 3.0,
                    1 => 5.0,
                    _ => 7.0,
                };
                let selected = (style.stroke_width - w).abs() < 1.0;
                let ell = windows::Win32::Graphics::Direct2D::D2D1_ELLIPSE {
                    point: Vector2 { X: cx, Y: cy },
                    radiusX: dot_r,
                    radiusY: dot_r,
                };
                unsafe {
                    brush.SetColor(&to_color_f(
                        if selected {
                            Rgba::rgb(0x07, 0xC1, 0x60)
                        } else {
                            Rgba::rgba(255, 255, 255, 190)
                        },
                        1.0,
                    ));
                    rt.FillEllipse(&ell, brush);
                }
                cx += 26.0;
            }

            cx += 10.0;
            for &col in &WECHAT_PALETTE {
                let ell = windows::Win32::Graphics::Direct2D::D2D1_ELLIPSE {
                    point: Vector2 { X: cx, Y: cy },
                    radiusX: 7.5,
                    radiusY: 7.5,
                };
                unsafe {
                    brush.SetColor(&to_color_f(col, 1.0));
                    rt.FillEllipse(&ell, brush);
                    if col == style.color {
                        let ring = windows::Win32::Graphics::Direct2D::D2D1_ELLIPSE {
                            point: Vector2 { X: cx, Y: cy },
                            radiusX: 10.0,
                            radiusY: 10.0,
                        };
                        brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.95));
                        rt.DrawEllipse(&ring, brush, 1.5, None);
                    }
                }
                cx += 24.0;
            }

            for pill_info in subbar_pills {
                if pill_info.label.is_empty() {
                    continue;
                }
                let pill = shift(pill_info.rect);
                let prr = D2D1_ROUNDED_RECT {
                    rect: pill,
                    radiusX: 5.0,
                    radiusY: 5.0,
                };
                let wide: Vec<u16> = pill_info.label.encode_utf16().collect();
                let bg = if pill_info.active {
                    Rgba::rgba(0x07, 0xC1, 0x60, 0x48)
                } else {
                    Rgba::rgba(255, 255, 255, 28)
                };
                let fg = if pill_info.active {
                    Rgba::rgb(0x07, 0xC1, 0x60)
                } else {
                    Rgba::rgba(255, 255, 255, 235)
                };
                unsafe {
                    brush.SetColor(&to_color_f(bg, 1.0));
                    rt.FillRoundedRectangle(&prr, brush);
                    if pill_info.active {
                        brush.SetColor(&to_color_f(Rgba::rgba(0x07, 0xC1, 0x60, 0xA0), 1.0));
                        rt.DrawRoundedRectangle(&prr, brush, 0.85, None);
                    }
                    brush.SetColor(&to_color_f(fg, 1.0));
                    rt.DrawText(
                        &wide,
                        &formats.ui,
                        &D2D_RECT_F {
                            left: pill.left + 8.0,
                            top: pill.top,
                            right: pill.right - 4.0,
                            bottom: pill.bottom,
                        },
                        brush,
                        Default::default(),
                        Default::default(),
                    );
                }
            }
        }

        // Paint hover tooltip last so `sub_bar` never covers it, and clamp horizontally within `monitor_w`.
        if let Some(hi) = hovered_idx
            && let Some(&(action, _)) = TOOLBAR_ITEMS.get(hi)
        {
            let tip = toolbar_tooltip(action, language);
            let tip_w = (tip.chars().count() as f32 * 9.5 + 18.0).clamp(64.0, 220.0);
            let tip_h = 22.0f32;
            let btn_cx = (main_bar.x + TOOLBAR_PAD_X + (hi as i32) * (TOOLBAR_BTN_W + TOOLBAR_GAP))
                as f32
                + TOOLBAR_BTN_W as f32 * 0.5
                - origin.0;
            let max_x = (monitor_w - tip_w - 4.0).max(4.0);
            let tip_x = (btn_cx - tip_w * 0.5).clamp(4.0, max_x);
            let bar_top = main_bar.y as f32 - origin.1;
            let tip_y = if bar_top >= tip_h + 8.0 {
                bar_top - tip_h - 6.0
            } else {
                sub_bar.unwrap_or(main_bar).bottom() as f32 - origin.1 + 6.0
            };
            let tr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: tip_x,
                    top: tip_y,
                    right: tip_x + tip_w,
                    bottom: tip_y + tip_h,
                },
                radiusX: 5.0,
                radiusY: 5.0,
            };
            let wide: Vec<u16> = tip.encode_utf16().collect();
            unsafe {
                brush.SetColor(&to_color_f(Rgba::rgba(0x14, 0x14, 0x18, 0xEC), 1.0));
                rt.FillRoundedRectangle(&tr, brush);
                brush.SetColor(&to_color_f(Rgba::rgba(255, 255, 255, 45), 1.0));
                rt.DrawRoundedRectangle(&tr, brush, 0.8, None);
                brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.95));
                rt.DrawText(
                    &wide,
                    &formats.ui,
                    &D2D_RECT_F {
                        left: tip_x + 8.0,
                        top: tip_y,
                        right: tip_x + tip_w - 6.0,
                        bottom: tip_y + tip_h,
                    },
                    brush,
                    Default::default(),
                    Default::default(),
                );
            }
        }
    }

    fn draw_magnifier(
        rt: &ID2D1RenderTarget,
        brush: &ID2D1SolidColorBrush,
        formats: &OverlayFormats,
        mag: &MagnifierSnapshot,
        bounds: RectI32,
        language: UiLanguage,
    ) {
        let cell = 10i32;
        let grid_px = (MAGNIFIER_GRID as i32) * cell; // 150px
        let info_h = 54i32;
        let loupe_w = grid_px + 4;
        let loupe_h = grid_px + info_h + 4;
        let local_cx = mag.virtual_x - bounds.x;
        let local_cy = mag.virtual_y - bounds.y;
        let rect = place_magnifier_rect(
            local_cx,
            local_cy,
            bounds.width,
            bounds.height,
            loupe_w,
            loupe_h,
        );

        let outer = rect_to_d2d(rect);
        let rr = D2D1_ROUNDED_RECT {
            rect: outer,
            radiusX: 8.0,
            radiusY: 8.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0x14, 0x14, 0x16, 0xEE), 1.0));
            rt.FillRoundedRectangle(&rr, brush);
        }

        let gx = rect.x + 2;
        let gy = rect.y + 2;
        for row in 0..MAGNIFIER_GRID {
            for col in 0..MAGNIFIER_GRID {
                let col_px =
                    mag.pixels[row * MAGNIFIER_GRID + col].unwrap_or(Rgba::rgb(0x1A, 0x1A, 0x1C));
                let cr = D2D_RECT_F {
                    left: (gx + col as i32 * cell) as f32,
                    top: (gy + row as i32 * cell) as f32,
                    right: (gx + (col as i32 + 1) * cell) as f32,
                    bottom: (gy + (row as i32 + 1) * cell) as f32,
                };
                unsafe {
                    brush.SetColor(&to_color_f(col_px, 1.0));
                    rt.FillRectangle(&cr, brush);
                }
            }
        }

        // Center crosshair highlighting the exact sampled pixel
        let mid = (MAGNIFIER_GRID / 2) as i32;
        let center_r = D2D_RECT_F {
            left: (gx + mid * cell) as f32,
            top: (gy + mid * cell) as f32,
            right: (gx + (mid + 1) * cell) as f32,
            bottom: (gy + (mid + 1) * cell) as f32,
        };
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgba(0x07, 0xC1, 0x60, 0xD8), 1.0));
            rt.DrawRectangle(&center_r, brush, 1.5, None);
            brush.SetColor(&to_color_f(Rgba::rgba(255, 255, 255, 52), 1.0));
            rt.DrawRoundedRectangle(&rr, brush, 1.0, None);
        }

        // Info footer: color swatch + formatted color + coords + C/Tab hint
        let fy = (gy + grid_px + 6) as f32;
        let swatch = D2D_RECT_F {
            left: (gx + 6) as f32,
            top: fy + 2.0,
            right: (gx + 20) as f32,
            bottom: fy + 16.0,
        };
        unsafe {
            brush.SetColor(&to_color_f(mag.center_color, 1.0));
            rt.FillRectangle(&swatch, brush);
            brush.SetColor(&to_color_f(Rgba::rgba(255, 255, 255, 160), 1.0));
            rt.DrawRectangle(&swatch, brush, 0.75, None);
        }

        let line1: Vec<u16> = mag.formatted_color.encode_utf16().collect();
        let line2_str = match language {
            UiLanguage::Zh => format!("({}, {})  C复制 · Tab切换", mag.virtual_x, mag.virtual_y),
            UiLanguage::En => format!("({}, {})  C Copy · Tab", mag.virtual_x, mag.virtual_y),
        };
        let line2: Vec<u16> = line2_str.encode_utf16().collect();
        unsafe {
            brush.SetColor(&to_color_f(Rgba::rgb(255, 255, 255), 0.95));
            rt.DrawText(
                &line1,
                &formats.mono,
                &D2D_RECT_F {
                    left: (gx + 26) as f32,
                    top: fy,
                    right: (rect.right() - 4) as f32,
                    bottom: fy + 18.0,
                },
                brush,
                Default::default(),
                Default::default(),
            );
            brush.SetColor(&to_color_f(Rgba::rgba(255, 255, 255, 170), 1.0));
            rt.DrawText(
                &line2,
                &formats.mono,
                &D2D_RECT_F {
                    left: (gx + 6) as f32,
                    top: fy + 22.0,
                    right: (rect.right() - 4) as f32,
                    bottom: fy + 42.0,
                },
                brush,
                Default::default(),
                Default::default(),
            );
        }
    }

    fn is_shift_down() -> bool {
        (unsafe { GetKeyState(VK_SHIFT.0 as i32) } as u16 & 0x8000) != 0
    }

    fn is_ctrl_down() -> bool {
        (unsafe { GetKeyState(VK_CONTROL.0 as i32) } as u16 & 0x8000) != 0
    }

    fn vk_to_overlay_key(vk: u16) -> Option<OverlayKey> {
        if vk == VK_ESCAPE.0 {
            Some(OverlayKey::Escape)
        } else if vk == VK_TAB.0 {
            Some(OverlayKey::Tab)
        } else if vk == VK_RETURN.0 {
            Some(OverlayKey::Return)
        } else if vk == VK_DELETE.0 {
            Some(OverlayKey::Delete)
        } else if vk == VK_BACK.0 {
            Some(OverlayKey::Backspace)
        } else if vk == VK_LEFT.0 {
            Some(OverlayKey::Left)
        } else if vk == VK_RIGHT.0 {
            Some(OverlayKey::Right)
        } else if vk == VK_UP.0 {
            Some(OverlayKey::Up)
        } else if vk == VK_DOWN.0 {
            Some(OverlayKey::Down)
        } else if vk == VK_PRIOR.0 {
            Some(OverlayKey::PageUp)
        } else if vk == VK_NEXT.0 {
            Some(OverlayKey::PageDown)
        } else if vk == VK_HOME.0 {
            Some(OverlayKey::Home)
        } else if vk == VK_END.0 {
            Some(OverlayKey::End)
        } else if (b'A' as u16..=b'Z' as u16).contains(&vk)
            || (b'0' as u16..=b'9' as u16).contains(&vk)
        {
            Some(OverlayKey::Char(vk as u8))
        } else {
            None
        }
    }

    fn update_ime_anchor(hwnd: HWND, session: &mut OverlaySession, mon_idx: usize) {
        let Some(te) = &session.interaction.text_edit else {
            return;
        };
        let Some(mon) = session.monitors.get(mon_idx) else {
            return;
        };
        let line = te.active_line();
        let line_h = te.style.font_size.clamp(12.0, 64.0) * 1.32;
        let active_line_text = if line.ime_comp.is_empty() {
            line.committed_prefix.to_string()
        } else {
            format!("{}{}", line.committed_prefix, line.ime_comp)
        };
        let active_w = if active_line_text.is_empty() {
            0.0
        } else {
            measure_text_block(
                &session.dwrite,
                &mut session.annot_cache,
                &active_line_text,
                &te.style,
            )
            .0
        };
        let virt_pos = session.interaction.doc_to_virtual_point(te.pos);
        let lx = (virt_pos.x - mon.frame.bounds_px.x as f32 + active_w).round() as i32;
        let ly = (virt_pos.y - mon.frame.bounds_px.y as f32
            + (line.line_index as f32 + 1.0) * line_h)
            .round() as i32;

        let himc = unsafe { ImmGetContext(hwnd) };
        if !himc.is_invalid() {
            let cf = COMPOSITIONFORM {
                dwStyle: CFS_POINT,
                ptCurrentPos: POINT { x: lx, y: ly },
                ..Default::default()
            };
            let cand = CANDIDATEFORM {
                dwIndex: 0,
                dwStyle: CFS_CANDIDATEPOS,
                ptCurrentPos: POINT { x: lx, y: ly + 4 },
                ..Default::default()
            };
            unsafe {
                let _ = ImmSetCompositionWindow(himc, &cf);
                let _ = ImmSetCandidateWindow(himc, &cand);
                let _ = ImmReleaseContext(hwnd, himc);
            }
        }
    }

    fn read_ime_string(
        hwnd: HWND,
        index: windows::Win32::UI::Input::Ime::IME_COMPOSITION_STRING,
    ) -> Option<String> {
        let himc = unsafe { ImmGetContext(hwnd) };
        if himc.is_invalid() {
            return None;
        }
        let byte_len = unsafe { ImmGetCompositionStringW(himc, index, None, 0) };
        let result = if byte_len == 0 {
            Some(String::new())
        } else if byte_len > 0 {
            let u16_len = (byte_len as usize).div_ceil(2);
            let mut buf = vec![0u16; u16_len];
            let written = unsafe {
                ImmGetCompositionStringW(
                    himc,
                    index,
                    Some(buf.as_mut_ptr().cast()),
                    (u16_len * 2) as u32,
                )
            };
            if written == 0 {
                Some(String::new())
            } else if written > 0 {
                let chars = (written as usize) / 2;
                Some(String::from_utf16_lossy(&buf[..chars.min(buf.len())]))
            } else {
                None
            }
        } else {
            None
        };
        unsafe {
            let _ = ImmReleaseContext(hwnd, himc);
        }
        result
    }

    fn execute_post_actions(session: &Rc<RefCell<OverlaySession>>, actions: OverlayPostActions) {
        if actions.release_capture {
            let _ = unsafe { ReleaseCapture() };
        }
        if let Some(cap) = actions.set_capture_hwnd {
            let _ = unsafe { SetCapture(cap) };
        }
        if let Some(ime_hwnd) = actions.update_ime_hwnd
            && let Ok(mut st) = session.try_borrow_mut()
        {
            let active_mon = st.interaction.active_monitor;
            update_ime_anchor(ime_hwnd, &mut st, active_mon);
        }
        if actions.arm_toast_timer {
            let active_hwnd = session.try_borrow().ok().and_then(|st| {
                st.monitors
                    .get(st.interaction.active_monitor)
                    .map(|m| m.hwnd)
            });
            if let Some(h) = active_hwnd {
                let _ =
                    unsafe { SetTimer(Some(h), TIMER_OVERLAY_TOAST, TOAST_AUTO_CLEAR_MS, None) };
            }
        }
        if actions.invalidation.needs_invalidation()
            && let Ok(st) = session.try_borrow()
        {
            actions.invalidation.for_each_target(
                st.interaction.active_monitor,
                st.monitors.len(),
                |idx| {
                    let _ = unsafe { InvalidateRect(Some(st.monitors[idx].hwnd), None, false) };
                },
            );
        }
        if actions.run_save_as {
            let (hwnds, active_idx, shot_cfg, lang) = session
                .try_borrow()
                .map(|st| {
                    let hs: Vec<HWND> = st.monitors.iter().map(|m| m.hwnd).collect();
                    (
                        hs,
                        st.interaction.active_monitor,
                        st.interaction.config.clone(),
                        st.interaction.language,
                    )
                })
                .unwrap_or_else(|_| (Vec::new(), 0, ScreenshotConfig::default(), UiLanguage::En));

            // Temporarily hide topmost overlay windows so they never obscure the native Save As dialog.
            for &h in &hwnds {
                let _ = unsafe { ShowWindow(h, SW_HIDE) };
            }

            let dialog_res = prompt_save_as_dialog(None, &shot_cfg, lang);

            match dialog_res {
                Ok(Some(chosen)) => {
                    let follow_up = {
                        if let Ok(mut st) = session.try_borrow_mut() {
                            let mut next = OverlayPostActions::default();
                            st.finish_capture(
                                false,
                                Some((chosen.path, chosen.format)),
                                false,
                                &mut next,
                            );
                            Some(next)
                        } else {
                            None
                        }
                    };
                    if let Some(next) = follow_up {
                        execute_post_actions(session, next);
                    }
                }
                Ok(None) => {
                    // User cancelled Save As: restore overlay focus while keeping Annotating state intact.
                    for (idx, &h) in hwnds.iter().enumerate() {
                        let _ = unsafe {
                            ShowWindow(
                                h,
                                if idx == active_idx {
                                    SW_SHOW
                                } else {
                                    SW_SHOWNOACTIVATE
                                },
                            )
                        };
                    }
                    if let Some(&focus_hwnd) = hwnds.get(active_idx) {
                        unsafe {
                            let _ = SetForegroundWindow(focus_hwnd);
                            let _ = SetFocus(Some(focus_hwnd));
                        }
                    }
                    for &h in &hwnds {
                        let _ = unsafe { InvalidateRect(Some(h), None, false) };
                    }
                }
                Err(_) => {
                    for (idx, &h) in hwnds.iter().enumerate() {
                        let _ = unsafe {
                            ShowWindow(
                                h,
                                if idx == active_idx {
                                    SW_SHOW
                                } else {
                                    SW_SHOWNOACTIVATE
                                },
                            )
                        };
                    }
                    if let Some(&focus_hwnd) = hwnds.get(active_idx) {
                        unsafe {
                            let _ = SetForegroundWindow(focus_hwnd);
                            let _ = SetFocus(Some(focus_hwnd));
                        }
                    }
                    let follow_up = {
                        if let Ok(mut st) = session.try_borrow_mut() {
                            let mut next = OverlayPostActions::default();
                            let msg = match lang {
                                UiLanguage::Zh => "无法打开另存为对话框",
                                UiLanguage::En => "Unable to open Save As dialog",
                            };
                            st.set_toast(msg, &mut next);
                            next.invalidation = next.invalidation.merge(InvalidationScope::All);
                            Some(next)
                        } else {
                            None
                        }
                    };
                    if let Some(next) = follow_up {
                        execute_post_actions(session, next);
                    }
                }
            }
        }
        if let Some(scroll_rect) = actions.run_scroll_capture {
            let (hwnds, active_idx, mon_desc, lang) = session
                .try_borrow()
                .map(|st| {
                    let hs: Vec<HWND> = st.monitors.iter().map(|m| m.hwnd).collect();
                    let desc = st
                        .monitors
                        .get(st.interaction.active_monitor)
                        .map(|m| m.monitor_desc.clone());
                    (
                        hs,
                        st.interaction.active_monitor,
                        desc,
                        st.interaction.language,
                    )
                })
                .unwrap_or_else(|_| (Vec::new(), 0, None, UiLanguage::En));
            // Hide the full-screen frozen overlay windows while live scrolling captures the
            // underlying app; `capture_scrolling_region_with_hud` immediately displays the
            // click-through border (`WDA_EXCLUDEFROMCAPTURE`) and live preview side HUD.
            for &h in &hwnds {
                let _ = unsafe { ShowWindow(h, SW_HIDE) };
            }
            std::thread::sleep(std::time::Duration::from_millis(30));

            let scroll_res =
                capture_scrolling_region_with_hud(scroll_rect, mon_desc.as_ref(), 3, 220, lang);

            // Restore overlay windows and keyboard focus OUTSIDE any RefCell borrow.
            for (idx, &h) in hwnds.iter().enumerate() {
                let _ = unsafe {
                    ShowWindow(
                        h,
                        if idx == active_idx {
                            SW_SHOW
                        } else {
                            SW_SHOWNOACTIVATE
                        },
                    )
                };
            }
            if let Some(&focus_hwnd) = hwnds.get(active_idx) {
                unsafe {
                    let _ = SetForegroundWindow(focus_hwnd);
                    let _ = SetFocus(Some(focus_hwnd));
                }
            }

            match scroll_res {
                Ok(ScrollCaptureOutcome::Completed {
                    width,
                    height,
                    bgra,
                    frames_merged,
                    was_hdr_tonemapped,
                }) => {
                    let follow_up = {
                        if let Ok(mut st) = session.try_borrow_mut() {
                            let mut next = OverlayPostActions::default();
                            st.stitched_canvas = Some(StitchedCanvasBuffer::new(
                                width,
                                height,
                                bgra,
                                was_hdr_tonemapped,
                            ));
                            let cmd = st.interaction.enter_stitched_review(
                                scroll_rect,
                                width,
                                height,
                                frames_merged,
                                was_hdr_tonemapped,
                            );
                            if let Some(&focus_hwnd) = hwnds.get(active_idx) {
                                st.apply_command(cmd, focus_hwnd, &mut next);
                            } else {
                                next.arm_toast_timer = true;
                            }
                            next.invalidation = next.invalidation.merge(InvalidationScope::All);
                            Some(next)
                        } else {
                            None
                        }
                    };
                    if let Some(next) = follow_up {
                        execute_post_actions(session, next);
                    }
                }
                Ok(ScrollCaptureOutcome::Cancelled) | Err(_) => {
                    let cancelled = matches!(scroll_res, Ok(ScrollCaptureOutcome::Cancelled));
                    let follow_up = {
                        if let Ok(mut st) = session.try_borrow_mut() {
                            let mut next = OverlayPostActions::default();
                            let msg = match (st.interaction.language, cancelled) {
                                (UiLanguage::Zh, true) => "已取消滚动长截图",
                                (UiLanguage::En, true) => "Scrolling capture cancelled",
                                (UiLanguage::Zh, false) => "滚动长截图失败，请重试",
                                (UiLanguage::En, false) => "Scrolling capture failed",
                            };
                            st.set_toast(msg, &mut next);
                            next.invalidation = next.invalidation.merge(InvalidationScope::All);
                            Some(next)
                        } else {
                            None
                        }
                    };
                    if let Some(next) = follow_up {
                        execute_post_actions(session, next);
                    }
                }
            }
            return;
        }
        if actions.wake_exit
            && let Ok(st) = session.try_borrow()
            && let Some(first) = st.monitors.first()
        {
            let _ = unsafe { PostMessageW(Some(first.hwnd), WM_NULL, WPARAM(0), LPARAM(0)) };
        }
    }

    unsafe extern "system" fn overlay_wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        let ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *const WindowBinding;
        if ptr.is_null() {
            return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
        }
        let binding = unsafe { &*ptr };
        let mon_idx = binding.monitor_idx;

        match msg {
            WM_ERASEBKGND => LRESULT(1),
            WM_TIMER => {
                if wparam.0 == TIMER_OVERLAY_TOAST {
                    let _ = unsafe { KillTimer(Some(hwnd), TIMER_OVERLAY_TOAST) };
                    let actions = {
                        if let Ok(mut st) = binding.session.try_borrow_mut() {
                            let cmd = st.interaction.on_toast_timer();
                            let mut out = OverlayPostActions::default();
                            st.apply_command(cmd, hwnd, &mut out);
                            Some(out)
                        } else {
                            None
                        }
                    };
                    if let Some(a) = actions {
                        execute_post_actions(&binding.session, a);
                    }
                }
                LRESULT(0)
            }
            WM_PAINT => {
                let recreate = if let Ok(mut st) = binding.session.try_borrow_mut() {
                    st.render_monitor(mon_idx)
                } else {
                    false
                };
                let _ = unsafe { ValidateRect(Some(hwnd), None) };
                if recreate {
                    let _ = unsafe { InvalidateRect(Some(hwnd), None, false) };
                }
                LRESULT(0)
            }
            WM_CAPTURECHANGED | WM_CANCELMODE => {
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_capture_lost();
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_OVERLAY_UIA_SNAP_READY => {
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let drained = st.snap_engine.drain_completed();
                        if drained > 0 && st.interaction.needs_snap_update() {
                            let active_idx = st.interaction.active_monitor;
                            if let Some(mon) = st.monitors.get(active_idx) {
                                let bounds = mon.frame.bounds_px;
                                let (vx, vy) = st.interaction.cursor_virtual;
                                let snap = st.snap_engine.snap_at(vx, vy, bounds);
                                if st.interaction.hovered_snap_rect != Some(snap) {
                                    st.interaction.hovered_snap_rect = Some(snap);
                                    Some(OverlayPostActions {
                                        invalidation: InvalidationScope::ActiveOnly,
                                        ..Default::default()
                                    })
                                } else {
                                    None
                                }
                            } else {
                                None
                            }
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_OVERLAY_OCR_DONE => {
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        st.handle_async_ocr_done(&mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_MOUSEMOVE => {
                let shift = is_shift_down();
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let lx = (lparam.0 & 0xFFFF) as i16 as i32;
                        let ly = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                        let bounds = st.monitors[mon_idx].frame.bounds_px;
                        let vx = bounds.x + lx;
                        let vy = bounds.y + ly;
                        let snap = if st.interaction.needs_snap_update() {
                            Some(st.snap_engine.snap_at(vx, vy, bounds))
                        } else {
                            None
                        };
                        let cmd = st.interaction.on_mouse_move(mon_idx, vx, vy, shift, snap);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_LBUTTONDOWN => {
                let shift = is_shift_down();
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let lx = (lparam.0 & 0xFFFF) as i16 as i32;
                        let ly = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                        let bounds = st.monitors[mon_idx].frame.bounds_px;
                        let vx = bounds.x + lx;
                        let vy = bounds.y + ly;
                        let cmd = st.interaction.on_lbutton_down(mon_idx, vx, vy, shift);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_LBUTTONUP => {
                let shift = is_shift_down();
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_lbutton_up(shift);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_LBUTTONDBLCLK => {
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let lx = (lparam.0 & 0xFFFF) as i16 as i32;
                        let ly = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                        let bounds = st.monitors[mon_idx].frame.bounds_px;
                        let vx = bounds.x + lx;
                        let vy = bounds.y + ly;
                        let cmd = st.interaction.on_lbutton_dblclk(mon_idx, vx, vy);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_MOUSEWHEEL => {
                let delta = ((wparam.0 >> 16) & 0xFFFF) as u16 as i16;
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_mouse_wheel(delta);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_RBUTTONUP => {
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_rbutton_up();
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_IME_SETCONTEXT => {
                // Suppress default floating IME composition window because we render pre-edit inline.
                let filtered = LPARAM(lparam.0 & !(ISC_SHOWUICOMPOSITIONWINDOW as isize));
                unsafe { DefWindowProcW(hwnd, msg, wparam, filtered) }
            }
            WM_IME_STARTCOMPOSITION => {
                if let Ok(mut st) = binding.session.try_borrow_mut() {
                    update_ime_anchor(hwnd, &mut st, mon_idx);
                }
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
            WM_IME_COMPOSITION => {
                let lflags = lparam.0 as u32;
                let has_result = (lflags & GCS_RESULTSTR.0) != 0;
                let has_comp = (lflags & GCS_COMPSTR.0) != 0;
                let result = if has_result {
                    read_ime_string(hwnd, GCS_RESULTSTR)
                } else {
                    None
                };
                let comp = if has_comp {
                    read_ime_string(hwnd, GCS_COMPSTR)
                } else {
                    None
                };
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st
                            .interaction
                            .on_ime_composition(result.as_deref(), comp.as_deref());
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                if has_result || has_comp {
                    LRESULT(0)
                } else {
                    unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
                }
            }
            WM_IME_ENDCOMPOSITION => {
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_ime_end();
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
            WM_CHAR => {
                let ch_u32 = wparam.0 as u32;
                let ctrl = is_ctrl_down();
                let actions = {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_char(ch_u32, ctrl);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            WM_KEYDOWN => {
                let vk = wparam.0 as u16;
                let mods = OverlayModifiers {
                    shift: is_shift_down(),
                    ctrl: is_ctrl_down(),
                };
                let actions = if let Some(key) = vk_to_overlay_key(vk) {
                    if let Ok(mut st) = binding.session.try_borrow_mut() {
                        let mut out = OverlayPostActions::default();
                        let cmd = st.interaction.on_key_down(key, mods);
                        st.apply_command(cmd, hwnd, &mut out);
                        Some(out)
                    } else {
                        None
                    }
                } else {
                    None
                };
                if let Some(a) = actions {
                    execute_post_actions(&binding.session, a);
                }
                LRESULT(0)
            }
            _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
        }
    }

    /// Runs a full multi-monitor WeChat-style interactive screenshot & annotation session.
    ///
    /// Captures visible DWM windows and every monitor's framebuffer **before** showing the
    /// topmost overlays, then runs a clean modal event loop without posting `WM_QUIT` to the host.
    pub fn run_screenshot_session(
        monitors: &[MonitorDescriptor],
        config: &ScreenshotConfig,
        language: UiLanguage,
        excluded_hwnds: &[HWND],
    ) -> Result<ScreenshotOutcome, CaptureError> {
        if monitors.is_empty() {
            return Err(CaptureError::Backend("no monitors available".into()));
        }

        let snap_engine = WindowSnapEngine::capture_snapshot(excluded_hwnds);
        let mut backend = DxgiCaptureBackend::new();
        let frames = backend.capture_all_monitors(monitors)?;

        let hinst = unsafe { GetModuleHandleW(None) }
            .map_err(|e| CaptureError::Overlay(format!("GetModuleHandleW: {e}")))?;
        let class_name = w!("DLAND_CAPTURE_OVERLAY_WND");

        if OVERLAY_CLASS_REGISTERED.get().is_none() {
            let wc = WNDCLASSEXW {
                cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                style: CS_DBLCLKS,
                lpfnWndProc: Some(overlay_wnd_proc),
                hInstance: hinst.into(),
                hCursor: unsafe { LoadCursorW(None, IDC_CROSS) }.unwrap_or_default(),
                lpszClassName: class_name,
                ..Default::default()
            };
            let atom = unsafe { RegisterClassExW(&wc) };
            if atom != 0 {
                let _ = OVERLAY_CLASS_REGISTERED.set(true);
            }
        }

        let _com = ComGuard::init_sta();
        let wic: IWICImagingFactory =
            unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                .map_err(|e| CaptureError::Overlay(format!("WICImagingFactory: {e}")))?;
        let factory: ID2D1Factory =
            unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                .map_err(|e| CaptureError::Overlay(format!("D2D1CreateFactory: {e}")))?;
        let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
            .map_err(|e| CaptureError::Overlay(format!("DWriteCreateFactory: {e}")))?;
        let formats = OverlayFormats::new(&dwrite)?;
        let annot_cache = AnnotRenderCache::new(&factory, &dwrite);

        let mut cursor = POINT::default();
        let _ = unsafe { GetCursorPos(&mut cursor) };
        let mut active_monitor = 0usize;
        let mut overlays: Vec<MonitorOverlay> = Vec::with_capacity(frames.len());

        for (idx, frame) in frames.into_iter().enumerate() {
            if frame.bounds_px.contains(cursor.x, cursor.y) {
                active_monitor = idx;
            }
            let hwnd = match unsafe {
                CreateWindowExW(
                    WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
                    class_name,
                    w!("DLAND Capture"),
                    WS_POPUP | WS_CLIPCHILDREN,
                    frame.bounds_px.x,
                    frame.bounds_px.y,
                    frame.bounds_px.width.max(1),
                    frame.bounds_px.height.max(1),
                    None,
                    None,
                    Some(hinst.into()),
                    None,
                )
            } {
                Ok(h) => h,
                Err(e) => {
                    for existing in &overlays {
                        unsafe {
                            let _ = DestroyWindow(existing.hwnd);
                        }
                    }
                    return Err(CaptureError::Overlay(format!("CreateWindowExW: {e}")));
                }
            };

            let monitor_desc = monitors.get(idx).cloned().unwrap_or(MonitorDescriptor {
                device_name: format!("MON-{idx}"),
                monitor_rect: frame.bounds_px,
                work_rect: frame.bounds_px,
                dpi_x: frame.dpi_x,
                dpi_y: frame.dpi_y,
                is_primary: idx == 0,
            });

            overlays.push(MonitorOverlay {
                hwnd,
                monitor_desc,
                frame,
                rt: None,
                brush: None,
                base_bitmap: None,
                mosaic_bitmap: None,
                mosaic_bgra: Vec::new(),
                mosaic_sync: MosaicSyncTracker::default(),
                mosaic_rev_built: 0,
                beautify_bitmap: None,
                beautify_plan: BeautifyPreviewPlan::default(),
            });
        }

        let monitor_bounds: Vec<RectI32> = overlays.iter().map(|m| m.frame.bounds_px).collect();
        let interaction = OverlayInteractionState::new(
            monitor_bounds,
            active_monitor,
            (cursor.x, cursor.y),
            config.clone(),
            language,
        );

        let session = Rc::new(RefCell::new(OverlaySession {
            wic,
            factory,
            dwrite,
            formats,
            annot_cache,
            monitors: overlays,
            snap_engine,
            interaction,
            stitched_canvas: None,
            async_ocr: AsyncOcrCoordinator::default(),
            ocr_notify_hwnd: Arc::new(AtomicIsize::new(0)),
            finished: false,
            outcome: ScreenshotOutcome::Cancelled,
        }));

        let mut bindings: Vec<Box<WindowBinding>> = Vec::new();
        let hwnds: Vec<HWND> = session.borrow().monitors.iter().map(|m| m.hwnd).collect();
        for (idx, &hwnd) in hwnds.iter().enumerate() {
            let b = Box::new(WindowBinding {
                session: Rc::clone(&session),
                monitor_idx: idx,
            });
            let raw = &*b as *const WindowBinding as isize;
            unsafe { SetWindowLongPtrW(hwnd, GWLP_USERDATA, raw) };
            bindings.push(b);
        }

        // Attach the primary overlay HWND to the MTA UIA worker and seed the initial
        // snap highlight at the cursor before showing overlay windows.
        {
            let mut st = session.borrow_mut();
            if let Some(&primary_hwnd) = hwnds.first() {
                st.snap_engine
                    .set_notify_target(primary_hwnd, WM_OVERLAY_UIA_SNAP_READY);
                st.ocr_notify_hwnd
                    .store(primary_hwnd.0 as isize, Ordering::Release);
            }
            let bounds = st.monitors[active_monitor].frame.bounds_px;
            let snap = st.snap_engine.snap_at(cursor.x, cursor.y, bounds);
            st.interaction.hovered_snap_rect = Some(snap);
        }

        for (idx, &hwnd) in hwnds.iter().enumerate() {
            unsafe {
                let _ = ShowWindow(
                    hwnd,
                    if idx == active_monitor {
                        SW_SHOW
                    } else {
                        SW_SHOWNOACTIVATE
                    },
                );
                let _ = InvalidateRect(Some(hwnd), None, false);
            }
        }
        if let Some(&focus_hwnd) = hwnds.get(active_monitor) {
            unsafe {
                let _ = SetForegroundWindow(focus_hwnd);
                let _ = SetFocus(Some(focus_hwnd));
            }
        }

        // Modal loop exits when `session.finished` flips true. If `WM_QUIT` arrives (e.g.
        // tray Exit or OS shutdown), break cleanly and re-post it for the outer host loop.
        let mut msg = MSG::default();
        let mut quit_code: Option<i32> = None;
        while !session.borrow().finished {
            let ret = unsafe { GetMessageW(&mut msg, None, 0, 0) };
            if ret.0 == 0 {
                quit_code = Some(msg.wParam.0 as i32);
                break;
            }
            if ret.0 < 0 {
                break;
            }
            unsafe {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        // Clear UIA and async OCR worker notification targets before destroying overlay
        // windows so background threads never post to a destroyed HWND.
        {
            let mut st = session.borrow_mut();
            st.snap_engine.clear_notify_target();
            st.ocr_notify_hwnd.store(0, Ordering::Release);
            st.async_ocr.cancel();
        }

        // Detach userdata, stop any pending toast timers, and destroy every overlay window before dropping bindings.
        for &hwnd in &hwnds {
            unsafe {
                let _ = KillTimer(Some(hwnd), TIMER_OVERLAY_TOAST);
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
                let _ = DestroyWindow(hwnd);
            }
        }
        drop(bindings);

        if let Some(code) = quit_code {
            unsafe { PostQuitMessage(code) };
        }

        let outcome = std::mem::replace(
            &mut session.borrow_mut().outcome,
            ScreenshotOutcome::Cancelled,
        );
        Ok(outcome)
    }

    fn finalize_direct_capture(
        frame: CapturedFrame,
        config: &ScreenshotConfig,
        _owner: Option<HWND>,
    ) -> ScreenshotOutcome {
        let mut w = frame.bounds_px.width.max(1) as u32;
        let mut h = frame.bounds_px.height.max(1) as u32;
        let mut bgra = frame.bgra;
        if config.beautify_default {
            let (bw, bh, framed) = apply_beautify_frame(w, h, &bgra, &BeautifyOptions::default());
            w = bw;
            h = bh;
            bgra = framed;
        }

        let (copy_attempted, save_attempted) =
            resolve_direct_export_flags(config.auto_copy_on_finish, config.auto_save_on_finish);

        // Defer WIC encoding, clipboard preparation, thumbnail downscaling, and disk I/O to
        // `dland-app`'s async `IoWorker` so direct captures return to the UI loop immediately.
        ScreenshotOutcome::Completed(Box::new(CaptureResult {
            selection_px: frame.bounds_px,
            width: w,
            height: h,
            bgra: Arc::new(bgra),
            png_bytes: Vec::new(),
            saved_path: None,
            save_attempted,
            save_failed: false,
            drag_file_path: None,
            copy_attempted,
            copied_to_clipboard: false,
            was_hdr_tonemapped: frame.was_hdr_tonemapped,
            thumbnail_w: 0,
            thumbnail_h: 0,
            thumbnail_bgra: Vec::new(),
            updated_tool_styles: config.tool_styles.clone(),
            export_pending: true,
            save_as_target: None,
        }))
    }

    /// Immediately re-captures `last_region` without opening the interactive overlay,
    /// optionally applying `config.beautify_default`, respecting `config.auto_copy_on_finish`
    /// and `config.auto_save_on_finish`, and producing a `CaptureResult` ready for the
    /// Dynamic Island thumbnail capsule & drag-out.
    pub fn capture_repeat_last_region(
        monitors: &[MonitorDescriptor],
        last_region: RectI32,
        config: &ScreenshotConfig,
        owner: Option<HWND>,
    ) -> Result<ScreenshotOutcome, CaptureError> {
        let (target_mon, clamped_rect) =
            clamp_repeat_region(last_region, monitors).ok_or_else(|| {
                CaptureError::Backend("last region no longer intersects any monitor".into())
            })?;
        let mut backend = DxgiCaptureBackend::new();
        let frame = backend.capture_monitor_descriptor(target_mon)?;
        let cropped = frame
            .crop(clamped_rect)
            .ok_or_else(|| CaptureError::Backend("failed to crop repeated region".into()))?;
        Ok(finalize_direct_capture(cropped, config, owner))
    }

    /// Immediately captures the full monitor containing `cursor_pos` (falling back to the primary
    /// monitor) without opening the interactive overlay, supporting `beautify_default`, HDR
    /// tonemapping, and orthogonal auto-copy / auto-save.
    pub fn capture_fullscreen(
        monitors: &[MonitorDescriptor],
        cursor_pos: (i32, i32),
        config: &ScreenshotConfig,
        owner: Option<HWND>,
    ) -> Result<ScreenshotOutcome, CaptureError> {
        let target_mon = select_fullscreen_monitor(monitors, cursor_pos)
            .ok_or_else(|| CaptureError::Backend("no monitors available for capture".into()))?;
        let mut backend = DxgiCaptureBackend::new();
        let frame = backend.capture_monitor_descriptor(target_mon)?;
        Ok(finalize_direct_capture(frame, config, owner))
    }

    /// Immediately captures the current foreground application window without opening the
    /// interactive overlay, excluding minimized/invisible/cloaked/shell/DLAND windows,
    /// using `DWMWA_EXTENDED_FRAME_BOUNDS` (with `GetWindowRect` fallback) clamped to its monitor.
    pub fn capture_active_window(
        monitors: &[MonitorDescriptor],
        excluded_hwnds: &[isize],
        config: &ScreenshotConfig,
        owner: Option<HWND>,
    ) -> Result<ScreenshotOutcome, CaptureError> {
        let fg = unsafe { GetForegroundWindow() };
        if fg.0.is_null() {
            return Err(CaptureError::NoActiveWindow);
        }
        let root = unsafe { GetAncestor(fg, GA_ROOT) };
        let target_hwnd = if root.0.is_null() { fg } else { root };
        let hwnd_id = target_hwnd.0 as isize;

        let mut pid = 0u32;
        unsafe {
            let _ = GetWindowThreadProcessId(target_hwnd, Some(&mut pid));
        }
        let is_own_process = pid != 0 && pid == std::process::id();
        let is_visible = unsafe { IsWindowVisible(target_hwnd) }.as_bool();
        let is_iconic = is_visible && unsafe { IsIconic(target_hwnd) }.as_bool();

        let dwm_cloaked = if is_visible && !is_iconic {
            let mut cloaked = 0u32;
            unsafe {
                DwmGetWindowAttribute(
                    target_hwnd,
                    DWMWA_CLOAKED,
                    (&mut cloaked as *mut u32).cast(),
                    std::mem::size_of::<u32>() as u32,
                )
            }
            .is_ok()
            .then_some(cloaked)
        } else {
            None
        };

        let mut class_buf = [0u16; 128];
        let class_len = unsafe { GetClassNameW(target_hwnd, &mut class_buf) };
        let class_name = if class_len > 0 {
            String::from_utf16_lossy(&class_buf[..class_len as usize])
        } else {
            String::new()
        };

        let rect = if is_visible && !is_iconic && !dwm_cloaked.is_some_and(|c| c != 0) {
            let mut r = RECT::default();
            let got_dwm = unsafe {
                DwmGetWindowAttribute(
                    target_hwnd,
                    DWMWA_EXTENDED_FRAME_BOUNDS,
                    (&mut r as *mut RECT).cast(),
                    std::mem::size_of::<RECT>() as u32,
                )
            }
            .is_ok();
            if got_dwm || unsafe { GetWindowRect(target_hwnd, &mut r) }.is_ok() {
                Some(RectI32::new(
                    r.left,
                    r.top,
                    r.right - r.left,
                    r.bottom - r.top,
                ))
            } else {
                None
            }
        } else {
            None
        };

        let probe = ActiveWindowProbe {
            hwnd_id,
            is_visible,
            is_iconic,
            dwm_cloaked,
            is_own_process,
            class_name: &class_name,
            rect,
        };
        let window_rect = validate_active_window_probe(&probe, excluded_hwnds)
            .ok_or(CaptureError::NoActiveWindow)?;
        let (target_mon, clamped_rect) =
            clamp_repeat_region(window_rect, monitors).ok_or(CaptureError::NoActiveWindow)?;

        let mut backend = DxgiCaptureBackend::new();
        let frame = backend.capture_monitor_descriptor(target_mon)?;
        let cropped = frame
            .crop(clamped_rect)
            .ok_or_else(|| CaptureError::Backend("failed to crop active window".into()))?;
        Ok(finalize_direct_capture(cropped, config, owner))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_state() -> OverlayInteractionState {
        let monitors = vec![
            RectI32::new(0, 0, 1920, 1080),
            RectI32::new(1920, 0, 1920, 1080),
        ];
        OverlayInteractionState::new(
            monitors,
            0,
            (500, 400),
            ScreenshotConfig::default(),
            UiLanguage::En,
        )
    }

    fn make_annotating_state(sel: RectI32) -> OverlayInteractionState {
        let mut st = make_state();
        st.state = ScreenshotSessionState::Annotating;
        st.selection = Some(SelectionBox { rect: sel });
        st
    }

    #[test]
    fn compute_toolbar_rects_and_hit_test_toolbar_cover_active_inactive_and_subbar() {
        let mut st = make_annotating_state(RectI32::new(200, 200, 400, 300));

        // Inactive monitor gets no toolbar.
        assert!(st.compute_toolbar_rects(1).is_none());
        assert!(st.hit_test_toolbar(1, 220, 520).is_none());

        // Select tool: main bar present, subbar absent.
        let (main_bar, sub_bar) = st.compute_toolbar_rects(0).expect("main toolbar rect");
        assert!(sub_bar.is_none());
        let (tw, th) = st.toolbar_dimensions();
        assert_eq!(main_bar.width, tw);
        assert_eq!(main_bar.height, th);
        assert!(!st.hits_subbar(0, main_bar.x + 10, main_bar.bottom() + 10));

        // Hit-test every toolbar button center and confirm gap/outside misses.
        for i in 0..TOOLBAR_ITEMS.len() {
            let bx = main_bar.x + TOOLBAR_PAD_X + (i as i32) * (TOOLBAR_BTN_W + TOOLBAR_GAP);
            let by = main_bar.y + TOOLBAR_PAD_Y;
            assert_eq!(
                st.hit_test_toolbar(0, bx + TOOLBAR_BTN_W / 2, by + TOOLBAR_BTN_H / 2),
                Some(i)
            );
        }
        assert_eq!(st.hit_test_toolbar(0, main_bar.x - 1, main_bar.y), None);
        assert_eq!(
            st.hit_test_toolbar(0, main_bar.x + 1, main_bar.y + TOOLBAR_PAD_Y),
            None
        );

        // Selecting a drawing tool reveals the subbar below main_bar.
        st.tool = ScreenshotTool::Rect;
        let (main2, sub2) = st.compute_toolbar_rects(0).expect("toolbar with subbar");
        let sub = sub2.expect("subbar should be present for Rect tool");
        assert_eq!(sub.x, main2.x);
        assert_eq!(sub.y, main2.y + main2.height + 6);
        assert_eq!(sub.height, SUBBAR_H);
        assert!(st.hits_subbar(0, sub.x + 10, sub.y + 10));
        assert!(!st.hits_subbar(0, main2.x + 10, main2.y + 10));

        // In Selecting state, toolbar is never shown.
        st.state = ScreenshotSessionState::Selecting;
        assert!(st.compute_toolbar_rects(0).is_none());
    }

    #[test]
    fn handle_subbar_click_updates_stroke_palette_mode_and_persists_tool_styles() {
        let mut st = make_annotating_state(RectI32::new(200, 200, 400, 300));
        st.tool = ScreenshotTool::Rect;

        // Add and select a rect annotation so palette clicks also recolor it.
        let rect_id = st.doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(220, 220, 80, 60),
            },
            st.style.clone(),
        );
        st.doc.set_selected(Some(rect_id));
        let rev_before = st.doc_revision;

        let (_, sub) = st.compute_toolbar_rects(0).unwrap();
        let sub = sub.unwrap();
        let cy = sub.y + sub.height / 2;

        // Click 3rd stroke preset (6.0 px) -> updates both tool style and selected Rect.
        let stroke2_x = sub.x + 12 + 2 * 26 + 10;
        assert!(st.handle_subbar_click(0, stroke2_x, cy));
        assert_eq!(st.style.stroke_width, STROKE_PRESETS[2]);
        assert_eq!(
            st.doc.get(rect_id).unwrap().style.stroke_width,
            STROKE_PRESETS[2]
        );
        assert_eq!(
            st.config.tool_styles.get("rect").unwrap().stroke_width,
            STROKE_PRESETS[2]
        );

        // Click 4th WeChat palette color swatch.
        let pal_start = sub.x + 12 + 3 * 26 + 10;
        let pal3_x = pal_start + 3 * 24 + 10;
        assert!(st.handle_subbar_click(0, pal3_x, cy));
        assert_eq!(st.style.color, WECHAT_PALETTE[3]);
        assert_eq!(st.doc.get(rect_id).unwrap().style.color, WECHAT_PALETTE[3]);
        assert_eq!(st.doc_revision, rev_before + 2);

        // Click right-side mode toggle pill -> toggles filled for Rect and selected item.
        assert!(!st.style.filled);
        assert!(st.handle_subbar_click(0, sub.right() - 40, cy));
        assert!(st.style.filled);
        assert!(st.doc.get(rect_id).unwrap().style.filled);

        // Switch to Arrow and verify arrow_style cycles through all 3 modes.
        st.tool = ScreenshotTool::Arrow;
        let (_, arrow_sub) = st.compute_toolbar_rects(0).unwrap();
        let arrow_sub = arrow_sub.unwrap();
        let acy = arrow_sub.y + arrow_sub.height / 2;
        assert_eq!(st.arrow_style, ArrowStyle::WeChatTapered);
        assert!(st.handle_subbar_click(0, arrow_sub.right() - 40, acy));
        assert_eq!(st.arrow_style, ArrowStyle::Classic);
        assert!(st.handle_subbar_click(0, arrow_sub.right() - 40, acy));
        assert_eq!(st.arrow_style, ArrowStyle::Double);
        assert!(st.handle_subbar_click(0, arrow_sub.right() - 40, acy));
        assert_eq!(st.arrow_style, ArrowStyle::WeChatTapered);

        // Switch to Mosaic and toggle Pixelate <-> GaussianBlur.
        st.tool = ScreenshotTool::Mosaic;
        assert_eq!(st.mosaic_mode, MosaicMode::Pixelate);
        assert!(st.handle_subbar_click(0, arrow_sub.right() - 40, acy));
        assert_eq!(st.mosaic_mode, MosaicMode::GaussianBlur);

        // Switch to Text with live editor: stroke click maps font size and syncs editor.
        st.tool = ScreenshotTool::Text;
        st.text_edit = Some(InlineTextEditor::new(
            PointF32::new(250.0, 250.0),
            st.style.clone(),
        ));
        let stroke0_x = arrow_sub.x + 12 + 10;
        assert!(st.handle_subbar_click(0, stroke0_x, acy));
        assert_eq!(st.style.font_size, 15.0);
        assert_eq!(st.text_edit.as_ref().unwrap().style.font_size, 15.0);
        // Toggle text background pill.
        assert!(st.handle_subbar_click(0, arrow_sub.right() - 40, acy));
        assert!(st.style.text_bg_pill);
        assert!(st.text_edit.as_ref().unwrap().style.text_bg_pill);

        // Switch back to Rect via restore_tool_style and verify persisted color + stroke width.
        st.restore_tool_style(ScreenshotTool::Rect);
        assert_eq!(st.style.color, WECHAT_PALETTE[3]);
        assert_eq!(st.style.stroke_width, STROKE_PRESETS[2]);
    }

    #[test]
    fn shape_rect_and_build_preview_annotation_honor_shift_constraints() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 500, 400));

        // Free vs Shift-locked square rect (including negative drag direction).
        let free = OverlayInteractionState::shape_rect(
            PointF32::new(100.0, 100.0),
            PointF32::new(160.0, 130.0),
            false,
        );
        assert_eq!(free, RectI32::new(100, 100, 60, 30));

        let sq = OverlayInteractionState::shape_rect(
            PointF32::new(100.0, 100.0),
            PointF32::new(40.0, 70.0),
            true,
        );
        assert_eq!(sq, RectI32::new(40, 40, 60, 60));

        // Rect preview with Shift locks to square.
        st.drag = DragMode::Drawing {
            tool: ScreenshotTool::Rect,
            start: PointF32::new(150.0, 150.0),
            current: PointF32::new(230.0, 190.0),
            points: vec![],
        };
        let prev_free = st.build_preview_annotation(false).unwrap();
        assert!(matches!(
            prev_free.kind,
            AnnotationKind::Rect { rect } if rect == RectI32::new(150, 150, 80, 40)
        ));
        let prev_shift = st.build_preview_annotation(true).unwrap();
        assert!(matches!(
            prev_shift.kind,
            AnnotationKind::Rect { rect } if rect == RectI32::new(150, 150, 80, 80)
        ));

        // Line preview with Shift snaps to 15-degree increments (nearly horizontal -> 0 deg).
        st.drag = DragMode::Drawing {
            tool: ScreenshotTool::Line,
            start: PointF32::new(150.0, 150.0),
            current: PointF32::new(250.0, 155.0),
            points: vec![],
        };
        let line_shift = st.build_preview_annotation(true).unwrap();
        if let AnnotationKind::Line { start, end } = line_shift.kind {
            assert_eq!(start, PointF32::new(150.0, 150.0));
            assert!((end.y - 150.0).abs() < 1e-3);
            assert!(end.x > 249.0);
        } else {
            panic!("expected Line preview");
        }

        // StepBadge preview: short drag -> no tail, >= 16px drag -> has tail.
        st.drag = DragMode::Drawing {
            tool: ScreenshotTool::StepBadge,
            start: PointF32::new(200.0, 200.0),
            current: PointF32::new(205.0, 205.0),
            points: vec![],
        };
        let badge_short = st.build_preview_annotation(false).unwrap();
        assert!(matches!(
            badge_short.kind,
            AnnotationKind::StepBadge {
                number: 1,
                tail: None,
                ..
            }
        ));
        st.drag = DragMode::Drawing {
            tool: ScreenshotTool::StepBadge,
            start: PointF32::new(200.0, 200.0),
            current: PointF32::new(230.0, 200.0),
            points: vec![],
        };
        let badge_long = st.build_preview_annotation(false).unwrap();
        assert!(matches!(
            badge_long.kind,
            AnnotationKind::StepBadge {
                number: 1,
                tail: Some(_),
                ..
            }
        ));

        // Mosaic preview clamps intensity from stroke_width * 3.0 into [8.0, 28.0].
        st.style.stroke_width = 6.0;
        st.drag = DragMode::Drawing {
            tool: ScreenshotTool::Mosaic,
            start: PointF32::new(120.0, 120.0),
            current: PointF32::new(180.0, 160.0),
            points: vec![],
        };
        let mosaic_prev = st.build_preview_annotation(true).unwrap();
        assert!(matches!(
            mosaic_prev.kind,
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(r),
                intensity,
            } if r == RectI32::new(120, 120, 60, 40) && (intensity - 18.0).abs() < 1e-3
        ));
    }

    #[test]
    fn execute_toolbar_action_dispatches_tools_undo_redo_beautify_and_effects() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 400, 300));

        // Selecting a tool activates it; clicking the same tool toggles back to Select.
        let cmd = st.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Ellipse), false);
        assert!(cmd.needs_invalidate());
        assert_eq!(st.tool, ScreenshotTool::Ellipse);
        let cmd = st.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Ellipse), false);
        assert!(cmd.needs_invalidate());
        assert_eq!(st.tool, ScreenshotTool::Select);

        // Undo / Redo bump both doc_revision and mosaic_revision.
        st.doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(120, 120, 50, 50),
            },
            st.style.clone(),
        );
        let drev = st.doc_revision;
        let mrev = st.mosaic_revision;
        let undo_cmd = st.execute_toolbar_action(ToolbarAction::Undo, false);
        assert!(undo_cmd.needs_invalidate());
        assert_eq!(st.doc.items().len(), 0);
        assert_eq!(st.doc_revision, drev + 1);
        assert_eq!(st.mosaic_revision, mrev + 1);

        let redo_cmd = st.execute_toolbar_action(ToolbarAction::Redo, false);
        assert!(redo_cmd.needs_invalidate());
        assert_eq!(st.doc.items().len(), 1);
        assert_eq!(st.doc_revision, drev + 2);
        assert_eq!(st.mosaic_revision, mrev + 2);

        // Beautify toggle and Shift-cycle preset.
        assert!(!st.beautify_enabled);
        let b_on = st.execute_toolbar_action(ToolbarAction::Beautify, false);
        assert!(st.beautify_enabled);
        assert!(b_on.arm_toast_timer && b_on.needs_invalidate());
        assert!(st.status_toast.as_deref().unwrap().contains("Beautify ON"));
        let first_preset = st.beautify_preset;
        let b_cycle = st.execute_toolbar_action(ToolbarAction::Beautify, true);
        assert!(st.beautify_enabled);
        assert_ne!(st.beautify_preset, first_preset);
        assert!(b_cycle.arm_toast_timer);
        let b_off = st.execute_toolbar_action(ToolbarAction::Beautify, false);
        assert!(!st.beautify_enabled);
        assert!(b_off.arm_toast_timer);
        assert_eq!(st.status_toast.as_deref(), Some("Beautify OFF"));
        let cleared = st.on_toast_timer();
        assert!(cleared.needs_invalidate());
        assert!(st.status_toast.is_none());

        // Side-effect toolbar actions emit exact OverlayEffect variants.
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::PrivacyRedact, false)
                .effect,
            Some(OverlayEffect::RunPrivacyRedact)
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Ocr, false).effect,
            Some(OverlayEffect::RunOcrAndQr)
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::ScrollCapture, false)
                .effect,
            Some(OverlayEffect::RunScrollCapture(RectI32::new(
                100, 100, 400, 300
            )))
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Pin, false).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: true
            })
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Save, false).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: true,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Done, false).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Cancel, false)
                .effect,
            Some(OverlayEffect::CancelSession)
        );
    }

    #[test]
    fn selection_drag_resize_arrow_nudge_and_click_to_snap_work_end_to_end() {
        // 1. Click-to-snap when pointer does not move >= 4px.
        let mut st = make_state();
        assert!(st.needs_snap_update());
        let mv = st.on_mouse_move(0, 300, 300, false, Some(RectI32::new(100, 100, 500, 400)));
        assert!(mv.needs_invalidate());
        let down = st.on_lbutton_down(0, 300, 300, false);
        assert!(down.set_capture);
        assert!(!st.needs_snap_update());
        let up = st.on_lbutton_up(false);
        assert!(up.release_capture);
        assert_eq!(st.state, ScreenshotSessionState::Annotating);
        assert_eq!(st.selection.unwrap().rect, RectI32::new(100, 100, 500, 400));

        // 2. Right-click from Annotating returns to Selecting and clears doc; second right-click cancels.
        let r1 = st.on_rbutton_up();
        assert!(r1.needs_invalidate());
        assert_eq!(st.state, ScreenshotSessionState::Selecting);
        assert!(st.selection.is_none());
        let r2 = st.on_rbutton_up();
        assert_eq!(r2.effect, Some(OverlayEffect::CancelSession));

        // 3. Shift-locked square drag selection.
        let mut st2 = make_state();
        st2.config.privacy_auto_redact = true;
        st2.on_lbutton_down(0, 200, 200, false);
        st2.on_mouse_move(0, 350, 260, true, None);
        let up2 = st2.on_lbutton_up(true);
        assert_eq!(st2.state, ScreenshotSessionState::Annotating);
        let rect = st2.selection.unwrap().rect;
        assert_eq!(rect.width, rect.height);
        assert_eq!(rect, RectI32::new(200, 200, 150, 150));
        // Auto privacy redact triggers once on initial selection commit.
        assert_eq!(up2.effect, Some(OverlayEffect::RunPrivacyRedact));
        assert!(st2.privacy_auto_ran);

        // 4. Resize selection by dragging bottom-right handle (350, 350) -> (400, 380).
        let down_handle = st2.on_lbutton_down(0, 350, 350, false);
        assert!(down_handle.set_capture);
        assert!(matches!(st2.drag, DragMode::ResizingSelection { .. }));
        st2.on_mouse_move(0, 400, 380, false, None);
        st2.on_lbutton_up(false);
        assert_eq!(
            st2.selection.unwrap().rect,
            RectI32::new(200, 200, 200, 180)
        );

        // 5. Arrow-key 1px and Shift+Arrow 10px nudging, clamped to monitor bounds.
        let n1 = st2.on_key_down(OverlayKey::Right, OverlayModifiers::default());
        assert!(n1.needs_invalidate());
        assert_eq!(
            st2.selection.unwrap().rect,
            RectI32::new(201, 200, 200, 180)
        );

        let n2 = st2.on_key_down(
            OverlayKey::Down,
            OverlayModifiers {
                shift: true,
                ctrl: false,
            },
        );
        assert!(n2.needs_invalidate());
        assert_eq!(
            st2.selection.unwrap().rect,
            RectI32::new(201, 210, 200, 180)
        );

        // Double-click inside selection in Select tool finishes capture.
        let dbl = st2.on_lbutton_dblclk(0, 250, 250);
        assert_eq!(
            dbl.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false
            })
        );
    }

    #[test]
    fn keyboard_shortcuts_and_annotation_move_delete_undo_redo() {
        let mut st = make_state();
        // Selecting state shortcuts: Tab cycles color format, C copies color.
        assert_eq!(st.color_format, ColorCopyFormat::Hex);
        st.on_key_down(OverlayKey::Tab, OverlayModifiers::default());
        assert_eq!(st.color_format, ColorCopyFormat::Rgb);
        let c_cmd = st.on_key_down(OverlayKey::Char(b'C'), OverlayModifiers::default());
        assert_eq!(c_cmd.effect, Some(OverlayEffect::CopyColorAtCursor));

        // Switch to Annotating and select Rect via '1' key, draw a rectangle, and commit.
        st.state = ScreenshotSessionState::Annotating;
        st.selection = Some(SelectionBox {
            rect: RectI32::new(100, 100, 600, 400),
        });
        st.on_key_down(OverlayKey::Char(b'1'), OverlayModifiers::default());
        assert_eq!(st.tool, ScreenshotTool::Rect);

        st.on_lbutton_down(0, 150, 150, false);
        st.on_mouse_move(0, 250, 220, false, None);
        st.on_lbutton_up(false);
        assert_eq!(st.doc.items().len(), 1);

        // Toggle back to Select tool via '1' again, drag the rect border to move it, and test capture-lost commit.
        st.on_key_down(OverlayKey::Char(b'1'), OverlayModifiers::default());
        assert_eq!(st.tool, ScreenshotTool::Select);
        let hit_down = st.on_lbutton_down(0, 150, 180, false);
        assert!(hit_down.set_capture);
        assert!(matches!(st.drag, DragMode::MovingAnnotation { .. }));
        st.on_mouse_move(0, 170, 190, false, None);
        let lost = st.on_capture_lost();
        assert!(lost.needs_invalidate());
        assert!(matches!(st.drag, DragMode::None));
        if let AnnotationKind::Rect { rect } = st.doc.items()[0].kind {
            assert_eq!(rect, RectI32::new(170, 160, 100, 70));
        } else {
            panic!("expected Rect annotation");
        }

        // Ctrl+Z undoes move; Ctrl+Shift+Z redoes move; Delete removes selected annotation.
        let ctrl = OverlayModifiers {
            ctrl: true,
            shift: false,
        };
        let ctrl_shift = OverlayModifiers {
            ctrl: true,
            shift: true,
        };
        st.on_key_down(OverlayKey::Char(b'Z'), ctrl);
        if let AnnotationKind::Rect { rect } = st.doc.items()[0].kind {
            assert_eq!(rect, RectI32::new(150, 150, 100, 70));
        }
        st.on_key_down(OverlayKey::Char(b'Z'), ctrl_shift);
        if let AnnotationKind::Rect { rect } = st.doc.items()[0].kind {
            assert_eq!(rect, RectI32::new(170, 160, 100, 70));
        }

        let del = st.on_key_down(OverlayKey::Delete, OverlayModifiers::default());
        assert!(del.needs_invalidate());
        assert!(st.doc.items().is_empty());

        // Ctrl+Y redoes after undo.
        st.on_key_down(OverlayKey::Char(b'Z'), ctrl);
        assert_eq!(st.doc.items().len(), 1);
        st.on_key_down(OverlayKey::Char(b'Y'), ctrl);
        assert!(st.doc.items().is_empty());

        // Export / action shortcuts in Annotating.
        assert_eq!(
            st.on_key_down(OverlayKey::Char(b'S'), ctrl).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: true,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Char(b'C'), ctrl).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Return, OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Char(b'P'), OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: true
            })
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Char(b'O'), OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::RunOcrAndQr)
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Char(b'R'), OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::RunPrivacyRedact)
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Char(b'L'), OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::RunScrollCapture(RectI32::new(
                100, 100, 600, 400
            )))
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Escape, OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::CancelSession)
        );
    }

    #[test]
    fn inline_text_and_ime_composition_commit_and_discard_whitespace() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 500, 400));
        // '8' selects Text tool.
        st.on_key_down(OverlayKey::Char(b'8'), OverlayModifiers::default());
        assert_eq!(st.tool, ScreenshotTool::Text);

        // Click inside selection starts InlineTextEditor.
        let click = st.on_lbutton_down(0, 200, 200, false);
        assert!(click.update_ime && click.needs_invalidate());
        assert!(st.text_edit.is_some());

        // IME composition: commit "你好" + pre-edit "世界".
        let ime = st.on_ime_composition(Some("你好"), Some("世界"));
        assert!(ime.update_ime && ime.needs_invalidate());
        assert_eq!(st.text_edit.as_ref().unwrap().combined_text(), "你好世界");

        // Regular WM_CHAR appends '!' and updates IME anchor.
        let ch = st.on_char('!' as u32, false);
        assert!(ch.update_ime && ch.needs_invalidate());

        // Pressing Esc while text_edit is active commits the text instead of cancelling session.
        let esc = st.on_key_down(OverlayKey::Escape, OverlayModifiers::default());
        assert!(esc.needs_invalidate());
        assert!(esc.effect.is_none());
        assert!(st.text_edit.is_none());
        assert_eq!(st.doc.items().len(), 1);
        assert!(matches!(
            &st.doc.items()[0].kind,
            AnnotationKind::Text { content, .. } if content == "你好!世界"
        ));

        // Start a second text edit, type whitespace only, and commit via Ctrl+Enter -> discarded.
        st.on_lbutton_down(0, 240, 240, false);
        st.on_char(' ' as u32, false);
        let commit_cmd = st.on_char(0x0D, true);
        assert!(commit_cmd.needs_invalidate());
        assert!(st.text_edit.is_none());
        assert_eq!(st.doc.items().len(), 1);

        // IME end clears stale composition string.
        st.on_lbutton_down(0, 260, 260, false);
        st.on_ime_composition(None, Some("zhong"));
        let end_cmd = st.on_ime_end();
        assert!(end_cmd.needs_invalidate());
        assert!(st.text_edit.as_ref().unwrap().ime_comp.is_empty());
    }

    #[test]
    fn rect_mostly_covered_checks_75_percent_threshold_and_deduplicates_redactions() {
        let existing = RectI32::new(0, 0, 100, 100);

        // Exact 75% overlap (75x100 inside 100x100) -> covered.
        assert!(OverlayInteractionState::rect_mostly_covered(
            RectI32::new(25, 0, 100, 100),
            existing
        ));
        // 74% overlap (74x100 inside 100x100) -> not covered.
        assert!(!OverlayInteractionState::rect_mostly_covered(
            RectI32::new(26, 0, 100, 100),
            existing
        ));
        // Disjoint -> not covered.
        assert!(!OverlayInteractionState::rect_mostly_covered(
            RectI32::new(200, 200, 40, 40),
            existing
        ));
        // Degenerate zero-area candidate -> treated as covered.
        assert!(OverlayInteractionState::rect_mostly_covered(
            RectI32::new(500, 500, 0, 20),
            existing
        ));

        // End-to-end deduplication in apply_privacy_redactions.
        let mut st = make_annotating_state(RectI32::new(0, 0, 500, 400));
        let make_mosaic = |r: RectI32| AnnotationKind::Mosaic {
            mode: MosaicMode::Pixelate,
            shape: MosaicShape::Rect(r),
            intensity: 14.0,
        };
        let (first_count, cmd1) =
            st.apply_privacy_redactions(vec![make_mosaic(RectI32::new(10, 10, 100, 20))]);
        assert_eq!(first_count, 1);
        assert!(cmd1.arm_toast_timer && cmd1.needs_invalidate());
        assert_eq!(st.doc.items().len(), 1);

        // Re-running with an 80%-overlapping rect + a disjoint rect only adds the disjoint one.
        let (second_count, _) = st.apply_privacy_redactions(vec![
            make_mosaic(RectI32::new(30, 10, 100, 20)), // 80% covered -> skipped
            make_mosaic(RectI32::new(200, 50, 80, 20)), // new -> added
        ]);
        assert_eq!(second_count, 1);
        assert_eq!(st.doc.items().len(), 2);

        // Re-running with only covered rects adds 0 and sets "No new" toast.
        let (third_count, cmd3) =
            st.apply_privacy_redactions(vec![make_mosaic(RectI32::new(200, 50, 80, 20))]);
        assert_eq!(third_count, 0);
        assert!(cmd3.arm_toast_timer);
        assert!(st.status_toast.as_deref().unwrap().contains("No new"));
    }

    #[test]
    fn double_click_at_inclusive_selection_boundaries_and_after_drag_release_finishes_capture() {
        let mut st = make_state();
        st.on_lbutton_down(0, 100, 100, false);
        st.on_mouse_move(0, 400, 300, false, None);
        st.on_lbutton_up(false);
        assert_eq!(st.state, ScreenshotSessionState::Annotating);
        let rect = st.selection.unwrap().rect;
        assert_eq!(rect, RectI32::new(100, 100, 300, 200));
        // RectI32::contains remains half-open for other callers.
        assert!(!rect.contains(rect.right(), rect.bottom()));

        // Immediately double-clicking at the drag-release corner (right, bottom) finishes capture.
        st.on_lbutton_down(0, rect.right(), rect.bottom(), false);
        st.on_lbutton_up(false);
        let dbl_corner = st.on_lbutton_dblclk(0, rect.right(), rect.bottom());
        assert_eq!(
            dbl_corner.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false,
            })
        );

        // Inclusive edges and all four corners finish capture.
        let boundary_pts = [
            (rect.x, rect.y),
            (rect.right(), rect.y),
            (rect.x, rect.bottom()),
            (rect.right(), rect.bottom()),
            (rect.right(), rect.y + 50),
            (rect.x + 50, rect.bottom()),
        ];
        for (px, py) in boundary_pts {
            let mut s = make_annotating_state(rect);
            let cmd = s.on_lbutton_dblclk(0, px, py);
            assert_eq!(
                cmd.effect,
                Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: false,
                }),
                "expected inclusive boundary double-click at ({px}, {py}) to finish capture"
            );
        }
    }

    #[test]
    fn double_click_outside_selection_or_on_toolbar_subbar_does_not_finish_capture() {
        let rect = RectI32::new(100, 100, 300, 200);
        let mut st = make_annotating_state(rect);

        // Clearly outside selection (including 1px outside every edge) does not finish.
        for (px, py) in [
            (rect.x - 1, rect.y),
            (rect.x, rect.y - 1),
            (rect.right() + 1, rect.bottom()),
            (rect.right(), rect.bottom() + 1),
            (800, 700),
        ] {
            assert_eq!(
                st.on_lbutton_dblclk(0, px, py).effect,
                None,
                "outside point ({px}, {py}) must not finish capture"
            );
        }

        // Inactive monitor does not finish.
        assert_eq!(st.on_lbutton_dblclk(1, 200, 200).effect, None);

        // Selecting state (before region confirmed) does not finish.
        let mut selecting = make_state();
        assert_eq!(selecting.on_lbutton_dblclk(0, 200, 200).effect, None);

        // Fullscreen selection docks toolbar + subbar INSIDE the selection; double-clicking on
        // toolbar button, toolbar padding, or subbar must NOT finish capture.
        let mut full = make_annotating_state(RectI32::new(0, 0, 1920, 1080));
        full.tool = ScreenshotTool::Rect;
        let (main_bar, sub_bar) = full.compute_toolbar_rects(0).unwrap();
        let sub_bar = sub_bar.unwrap();
        assert!(
            full.selection
                .unwrap()
                .rect
                .contains(main_bar.x + 2, main_bar.y + 2)
        );
        // Toolbar padding (not on a specific button)
        assert_eq!(
            full.on_lbutton_dblclk(0, main_bar.x + 2, main_bar.y + 2)
                .effect,
            None
        );
        // Toolbar button center
        assert_eq!(
            full.on_lbutton_dblclk(
                0,
                main_bar.x + TOOLBAR_PAD_X + TOOLBAR_BTN_W / 2,
                main_bar.y + TOOLBAR_PAD_Y + TOOLBAR_BTN_H / 2
            )
            .effect,
            None
        );
        // Subbar interior
        assert_eq!(
            full.on_lbutton_dblclk(0, sub_bar.x + 20, sub_bar.y + sub_bar.height / 2)
                .effect,
            None
        );
    }

    #[test]
    fn double_click_finishes_capture_with_every_annotation_tool_without_stray_artifacts() {
        let sel = RectI32::new(100, 100, 600, 400);
        let all_tools = [
            ScreenshotTool::Select,
            ScreenshotTool::Rect,
            ScreenshotTool::Ellipse,
            ScreenshotTool::Arrow,
            ScreenshotTool::Line,
            ScreenshotTool::Freehand,
            ScreenshotTool::Highlighter,
            ScreenshotTool::Mosaic,
            ScreenshotTool::Text,
            ScreenshotTool::StepBadge,
        ];

        for tool in all_tools {
            let mut st = make_annotating_state(sel);
            // Pre-populate a committed annotation to ensure double-click never undoes prior work.
            st.doc.add(
                AnnotationKind::Rect {
                    rect: RectI32::new(120, 120, 60, 40),
                },
                st.style.clone(),
            );
            st.doc_revision += 1;
            let initial_len = st.doc.items().len();
            let initial_step = st.doc.next_step_number();

            if tool != ScreenshotTool::Select {
                st.execute_toolbar_action(ToolbarAction::Tool(tool), false);
            }
            assert_eq!(st.tool, tool);

            // Simulate full Win32 double-click sequence: WM_LBUTTONDOWN -> WM_LBUTTONUP -> WM_LBUTTONDBLCLK.
            st.on_lbutton_down(0, 320, 260, false);
            st.on_lbutton_up(false);
            let dbl = st.on_lbutton_dblclk(0, 320, 260);

            assert_eq!(
                dbl.effect,
                Some(OverlayEffect::FinishCapture {
                    save_to_disk: false,
                    save_as: false,
                    pin_mode: false,
                }),
                "tool {tool:?} should finish capture on double-click"
            );
            assert_eq!(
                st.doc.items().len(),
                initial_len,
                "tool {tool:?} must not leave stray 1-click annotation in doc"
            );
            assert_eq!(
                st.doc.next_step_number(),
                initial_step,
                "tool {tool:?} must not leave step number incremented"
            );
            assert!(
                st.text_edit.is_none(),
                "tool {tool:?} must not leave an empty inline text editor open"
            );
            assert!(
                matches!(st.drag, DragMode::None),
                "tool {tool:?} must clear drag state on finish"
            );
        }

        // Tiny pointer jitter (<= 2px) during a Freehand double-click also leaves no stray dot.
        let mut st_jitter = make_annotating_state(sel);
        st_jitter.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Freehand), false);
        st_jitter.on_lbutton_down(0, 300, 250, false);
        st_jitter.on_mouse_move(0, 302, 251, false, None);
        st_jitter.on_lbutton_up(false);
        assert_eq!(st_jitter.doc.items().len(), 1);
        let dbl = st_jitter.on_lbutton_dblclk(0, 302, 251);
        assert_eq!(
            dbl.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false,
            })
        );
        assert!(st_jitter.doc.items().is_empty());

        // Active drag state is cleanly cleared and capture released if double-click arrives mid-drag.
        let mut st_drag = make_annotating_state(sel);
        st_drag.drag = DragMode::ResizingSelection {
            handle: ResizeHandle::Body,
            last_pt: (250, 250),
        };
        let dbl_drag = st_drag.on_lbutton_dblclk(0, 250, 250);
        assert!(dbl_drag.release_capture);
        assert!(matches!(st_drag.drag, DragMode::None));
        assert_eq!(
            dbl_drag.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false,
            })
        );
    }

    #[test]
    fn single_click_step_badge_and_active_text_editing_are_preserved() {
        let sel = RectI32::new(100, 100, 600, 400);

        // 1. Normal single-click StepBadge placement stays in doc, and a subsequent double-click
        // elsewhere preserves badge #1 while removing only the stray badge #2 from the double-click.
        let mut st = make_annotating_state(sel);
        st.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::StepBadge), false);
        st.on_lbutton_down(0, 200, 200, false);
        st.on_lbutton_up(false);
        assert_eq!(st.doc.items().len(), 1);
        assert_eq!(st.doc.next_step_number(), 2);

        st.on_lbutton_down(0, 420, 300, false);
        st.on_lbutton_up(false);
        assert_eq!(st.doc.items().len(), 2);
        let dbl = st.on_lbutton_dblclk(0, 420, 300);
        assert_eq!(
            dbl.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false,
            })
        );
        assert_eq!(st.doc.items().len(), 1);
        assert_eq!(st.doc.next_step_number(), 2);
        assert!(matches!(
            st.doc.items()[0].kind,
            AnnotationKind::StepBadge { number: 1, .. }
        ));

        // 2. Real Freehand stroke is preserved when followed by a double-click elsewhere.
        let mut st_pen = make_annotating_state(sel);
        st_pen.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Freehand), false);
        st_pen.on_lbutton_down(0, 150, 150, false);
        st_pen.on_mouse_move(0, 220, 190, false, None);
        st_pen.on_lbutton_up(false);
        assert_eq!(st_pen.doc.items().len(), 1);
        st_pen.on_lbutton_down(0, 350, 280, false);
        st_pen.on_lbutton_up(false);
        let dbl_pen = st_pen.on_lbutton_dblclk(0, 350, 280);
        assert!(dbl_pen.effect.is_some());
        assert_eq!(st_pen.doc.items().len(), 1);

        // 3. Active Text editing with non-empty text or IME composition is NOT discarded on direct
        // double-click.
        let mut st_txt = make_annotating_state(sel);
        st_txt.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Text), false);
        st_txt.on_lbutton_down(0, 220, 220, false);
        st_txt.on_char('H' as u32, false);
        st_txt.on_char('i' as u32, false);
        let blocked = st_txt.on_lbutton_dblclk(0, 220, 220);
        assert_eq!(blocked.effect, None);
        assert_eq!(st_txt.text_edit.as_ref().unwrap().content, "Hi");

        // Active IME composition (even with empty committed content) also blocks discard.
        let mut st_ime = make_annotating_state(sel);
        st_ime.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Text), false);
        st_ime.on_lbutton_down(0, 220, 220, false);
        st_ime.on_ime_composition(None, Some("ni"));
        let blocked_ime = st_ime.on_lbutton_dblclk(0, 220, 220);
        assert_eq!(blocked_ime.effect, None);
        assert_eq!(st_ime.text_edit.as_ref().unwrap().ime_comp, "ni");

        // Full Win32 double-click elsewhere while editing text commits the typed text on the
        // first click, discards the newly opened empty editor, and finishes capture cleanly.
        st_txt.on_lbutton_down(0, 400, 300, false);
        st_txt.on_lbutton_up(false);
        let dbl_txt = st_txt.on_lbutton_dblclk(0, 400, 300);
        assert_eq!(
            dbl_txt.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false,
            })
        );
        assert!(st_txt.text_edit.is_none());
        assert_eq!(st_txt.doc.items().len(), 1);
        assert!(matches!(
            &st_txt.doc.items()[0].kind,
            AnnotationKind::Text { content, .. } if content == "Hi"
        ));
    }

    #[test]
    fn mosaic_sync_tracker_uses_segment_dirty_rect_on_append_and_falls_back_on_edits() {
        let w = 800u32;
        let h = 600u32;
        let origin = (100, 50);

        let mut items = vec![Annotation {
            id: 1,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(vec![PointF32::new(150.0, 100.0)]),
                intensity: 12.0,
            },
            style: AnnotationStyle {
                stroke_width: 4.0,
                ..Default::default()
            },
        }];

        let mut tracker = MosaicSyncTracker::default();
        let b0 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &items);
        tracker.commit(b0, &items);

        // 1. Append a point far to the right -> dirty rect covers only the new segment.
        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Brush(pts),
            ..
        } = &mut items[0].kind
        {
            pts.push(PointF32::new(400.0, 100.0));
        }
        let b1 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &items);
        let d1 = tracker.plan_dirty_rect(w, h, origin, &items, b1).unwrap();
        tracker.commit(b1, &items);

        // Append a tiny 5px step at (405, 102) -> dirty rect should stay tiny near x=300..305 local.
        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Brush(pts),
            ..
        } = &mut items[0].kind
        {
            pts.push(PointF32::new(405.0, 102.0));
        }
        let b2 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &items);
        let d2 = tracker.plan_dirty_rect(w, h, origin, &items, b2).unwrap();
        assert!(
            d2.width < 60 && d2.height < 60,
            "expected compact segment dirty rect, got {d2:?} vs full bounds {b2:?}"
        );
        assert!(d2.width < d1.width);
        tracker.commit(b2, &items);

        // 2. Changing intensity must fall back to full union bounds.
        if let AnnotationKind::Mosaic {
            intensity,
            shape: MosaicShape::Brush(pts),
            ..
        } = &mut items[0].kind
        {
            *intensity = 24.0;
            pts.push(PointF32::new(410.0, 104.0));
        }
        let b3 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &items);
        let d3 = tracker.plan_dirty_rect(w, h, origin, &items, b3);
        assert_eq!(d3, union_opt_rect(b2, b3));
        tracker.commit(b3, &items);

        // 3. Translating the brush must fall back to full union bounds.
        items[0].translate(15.0, 10.0);
        let b4 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &items);
        let d4 = tracker.plan_dirty_rect(w, h, origin, &items, b4);
        assert_eq!(d4, union_opt_rect(b3, b4));
        tracker.commit(b4, &items);

        // 4. Clearing/undoing items must fall back to full union bounds (covering removed pixels).
        items.clear();
        let b5 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &items);
        let d5 = tracker.plan_dirty_rect(w, h, origin, &items, b5);
        assert_eq!(d5, union_opt_rect(b4, b5));

        // 5. Off-monitor append returns None so other monitors skip redundant work.
        let mut off_items = vec![Annotation {
            id: 2,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(vec![PointF32::new(-500.0, -500.0)]),
                intensity: 12.0,
            },
            style: AnnotationStyle {
                stroke_width: 4.0,
                ..Default::default()
            },
        }];
        let mut off_tracker = MosaicSyncTracker::default();
        let ob0 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &off_items);
        off_tracker.commit(ob0, &off_items);
        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Brush(pts),
            ..
        } = &mut off_items[0].kind
        {
            pts.push(PointF32::new(-480.0, -490.0));
        }
        let ob1 = crate::compositor::mosaic_annotations_bounds(w, h, origin, &off_items);
        assert_eq!(
            off_tracker.plan_dirty_rect(w, h, origin, &off_items, ob1),
            None
        );
        off_tracker.reset();
        assert_eq!(
            off_tracker.plan_dirty_rect(w, h, origin, &off_items, ob1),
            None
        );
    }

    #[test]
    fn async_ocr_state_machine_handles_completion_empty_privacy_supersede_and_cancel() {
        use crate::qr::DecodedQrCode;

        let sel = RectI32::new(100, 100, 400, 300);

        // 1. Normal OCR + QR completion finishes session and returns combined clipboard text.
        let mut st = make_annotating_state(sel);
        st.language = UiLanguage::Zh;
        let mut coord = AsyncOcrCoordinator::default();
        assert_eq!(
            st.ocr_in_progress_toast(AsyncOcrKind::OcrAndQr),
            "正在识别文字与二维码..."
        );
        assert_eq!(
            st.ocr_in_progress_toast(AsyncOcrKind::PrivacyRedact),
            "正在识别敏感信息..."
        );
        let (req1, latest1, slot1) = coord.begin_request(AsyncOcrKind::OcrAndQr);
        assert_eq!(req1, 1);
        assert!(coord.is_in_flight());

        let ext = OcrExtraction {
            full_text: "DLAND OCR".into(),
            words: Vec::new(),
            qr_codes: vec![DecodedQrCode {
                payload: "https://dland.app".into(),
                bounds: RectI32::new(10, 10, 40, 40),
                version: 1,
            }],
        };
        assert!(AsyncOcrCoordinator::complete_request(
            &latest1,
            &slot1,
            req1,
            AsyncOcrPayload::OcrAndQr(ext),
        ));
        let payload1 = coord
            .take_ready_result()
            .expect("matching request result must be delivered");
        assert!(!coord.is_in_flight());
        assert_eq!(
            st.apply_async_ocr_payload(payload1),
            AsyncOcrApplyOutcome::CompleteOcr {
                text: "DLAND OCR\nhttps://dland.app".into(),
                qr_count: 1,
            }
        );
        assert_eq!(st.state, ScreenshotSessionState::Completed);

        // 2. Empty OCR result stays in overlay and shows localized toast (Zh and En).
        let mut st_empty_zh = make_annotating_state(sel);
        st_empty_zh.language = UiLanguage::Zh;
        let empty_zh = st_empty_zh
            .apply_async_ocr_payload(AsyncOcrPayload::OcrAndQr(OcrExtraction::default()));
        match empty_zh {
            AsyncOcrApplyOutcome::StayInOverlay {
                cmd,
                redacted_count,
            } => {
                assert_eq!(redacted_count, 0);
                assert!(cmd.arm_toast_timer);
                assert!(cmd.needs_invalidate());
                assert_eq!(
                    st_empty_zh.status_toast.as_deref(),
                    Some("未识别到文字或二维码")
                );
                assert_eq!(st_empty_zh.state, ScreenshotSessionState::Annotating);
            }
            other => panic!("expected StayInOverlay, got {other:?}"),
        }

        let mut st_empty_en = make_annotating_state(sel);
        st_empty_en.language = UiLanguage::En;
        assert_eq!(
            st_empty_en.ocr_in_progress_toast(AsyncOcrKind::OcrAndQr),
            "Recognizing text & QR..."
        );
        assert_eq!(
            st_empty_en.ocr_in_progress_toast(AsyncOcrKind::PrivacyRedact),
            "Scanning sensitive info..."
        );
        let empty_en = st_empty_en
            .apply_async_ocr_payload(AsyncOcrPayload::OcrAndQr(OcrExtraction::default()));
        assert!(matches!(
            empty_en,
            AsyncOcrApplyOutcome::StayInOverlay {
                redacted_count: 0,
                ..
            }
        ));
        assert_eq!(
            st_empty_en.status_toast.as_deref(),
            Some("No text or QR code detected")
        );

        // 3. Privacy redaction applies mosaic annotations and bumps doc/mosaic revisions.
        let mut st_priv = make_annotating_state(sel);
        let rev_before = st_priv.mosaic_revision;
        let priv_outcome = st_priv.apply_async_ocr_payload(AsyncOcrPayload::PrivacyRedact {
            annotations: vec![AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Rect(RectI32::new(120, 140, 110, 24)),
                intensity: 12.0,
            }],
        });
        match priv_outcome {
            AsyncOcrApplyOutcome::StayInOverlay {
                cmd,
                redacted_count,
            } => {
                assert_eq!(redacted_count, 1);
                assert!(cmd.arm_toast_timer);
                assert!(cmd.needs_invalidate());
                assert_eq!(st_priv.doc.items().len(), 1);
                assert!(st_priv.mosaic_revision > rev_before);
                assert_eq!(st_priv.state, ScreenshotSessionState::Annotating);
            }
            other => panic!("expected StayInOverlay, got {other:?}"),
        }

        // 4. Consecutive triggers supersede earlier request_id; stale results are discarded.
        let mut coord_sup = AsyncOcrCoordinator::default();
        let (stale_id, latest_a, slot_a) = coord_sup.begin_request(AsyncOcrKind::OcrAndQr);
        let (fresh_id, latest_b, slot_b) = coord_sup.begin_request(AsyncOcrKind::PrivacyRedact);
        assert!(fresh_id > stale_id);
        assert_eq!(coord_sup.current_request_id(), fresh_id);

        // Stale worker finishing late must return false and must NOT populate the slot.
        assert!(!AsyncOcrCoordinator::complete_request(
            &latest_a,
            &slot_a,
            stale_id,
            AsyncOcrPayload::OcrAndQr(OcrExtraction {
                full_text: "STALE".into(),
                ..Default::default()
            }),
        ));
        assert!(coord_sup.take_ready_result().is_none());
        assert!(coord_sup.is_in_flight());

        // Fresh worker finishing populates the slot and is delivered cleanly.
        assert!(AsyncOcrCoordinator::complete_request(
            &latest_b,
            &slot_b,
            fresh_id,
            AsyncOcrPayload::PrivacyRedact {
                annotations: Vec::new(),
            },
        ));
        assert_eq!(
            coord_sup.take_ready_result(),
            Some(AsyncOcrPayload::PrivacyRedact {
                annotations: Vec::new(),
            })
        );
        assert!(!coord_sup.is_in_flight());

        // 5. Cancellation (Esc) invalidates in-flight request so late completion is dropped.
        let mut coord_cancel = AsyncOcrCoordinator::default();
        let (cancel_id, latest_c, slot_c) = coord_cancel.begin_request(AsyncOcrKind::OcrAndQr);
        coord_cancel.cancel();
        assert!(!coord_cancel.is_in_flight());
        assert!(!AsyncOcrCoordinator::complete_request(
            &latest_c,
            &slot_c,
            cancel_id,
            AsyncOcrPayload::OcrAndQr(OcrExtraction {
                full_text: "LATE AFTER ESC".into(),
                ..Default::default()
            }),
        ));
        assert!(coord_cancel.take_ready_result().is_none());
    }

    #[test]
    fn export_captured_image_reuses_png_and_defers_jpeg_fallback_across_all_configs() {
        let run_case = |requested_format: ScreenshotFormat,
                        save_attempted: bool,
                        copy_attempted: bool,
                        fail_save: bool,
                        fail_png_encode: bool| {
            let mut png_encodes = 0usize;
            let mut jpeg_encodes = 0usize;
            let mut saved_format: Option<ScreenshotFormat> = None;
            let mut saved_bytes: Option<Vec<u8>> = None;
            let mut copied_bytes: Option<Vec<u8>> = None;
            let mut cache_bytes: Option<Vec<u8>> = None;

            let outcome = export_captured_image_with(
                requested_format,
                save_attempted,
                copy_attempted,
                |fmt| match resolve_wic_output_format(fmt) {
                    ScreenshotFormat::Png => {
                        png_encodes += 1;
                        if fail_png_encode {
                            Err(CaptureError::Export("mock png encode error".into()))
                        } else {
                            Ok((b"PNG_PAYLOAD".to_vec(), ScreenshotFormat::Png))
                        }
                    }
                    ScreenshotFormat::Jpeg => {
                        jpeg_encodes += 1;
                        Ok((b"JPEG_PAYLOAD".to_vec(), ScreenshotFormat::Jpeg))
                    }
                    ScreenshotFormat::WebP => unreachable!("resolved format is never WebP"),
                },
                |bytes| {
                    copied_bytes = Some(bytes.to_vec());
                    Ok(())
                },
                |fmt, bytes| {
                    saved_format = Some(fmt);
                    saved_bytes = Some(bytes.to_vec());
                    if fail_save {
                        Err(CaptureError::Io("mock disk full".into()))
                    } else {
                        let ext = match fmt {
                            ScreenshotFormat::Jpeg => "jpg",
                            ScreenshotFormat::Png | ScreenshotFormat::WebP => "png",
                        };
                        Ok(PathBuf::from(format!("saved.{ext}")))
                    }
                },
                |bytes| {
                    cache_bytes = Some(bytes.to_vec());
                    Ok(PathBuf::from("cache.png"))
                },
            );

            (
                outcome,
                png_encodes,
                jpeg_encodes,
                saved_format,
                saved_bytes,
                copied_bytes,
                cache_bytes,
            )
        };

        // 1. PNG save + copy: encodes PNG once and reuses bytes for both clipboard and disk.
        let (out, png_n, jpg_n, s_fmt, s_bytes, c_bytes, cache_bytes) =
            run_case(ScreenshotFormat::Png, true, true, false, false);
        assert_eq!((png_n, jpg_n), (1, 0));
        assert_eq!(s_fmt, Some(ScreenshotFormat::Png));
        assert_eq!(s_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert_eq!(c_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert!(cache_bytes.is_none());
        assert!(out.copied_to_clipboard);
        assert!(!out.save_failed);
        assert_eq!(out.saved_path, Some(PathBuf::from("saved.png")));
        assert_eq!(out.drag_file_path, Some(PathBuf::from("saved.png")));
        assert_eq!(out.png_bytes, b"PNG_PAYLOAD");

        // 2. WebP fallback save (no copy): resolves to PNG and encodes PNG only once.
        let (out, png_n, jpg_n, s_fmt, s_bytes, c_bytes, cache_bytes) =
            run_case(ScreenshotFormat::WebP, true, false, false, false);
        assert_eq!((png_n, jpg_n), (1, 0));
        assert_eq!(s_fmt, Some(ScreenshotFormat::Png));
        assert_eq!(s_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert!(c_bytes.is_none());
        assert!(cache_bytes.is_none());
        assert!(!out.copied_to_clipboard);
        assert!(!out.save_failed);
        assert_eq!(out.saved_path, Some(PathBuf::from("saved.png")));
        assert_eq!(out.drag_file_path, Some(PathBuf::from("saved.png")));

        // 3. JPEG save only (no copy): encodes JPEG once and skips PNG completely.
        let (out, png_n, jpg_n, s_fmt, s_bytes, c_bytes, cache_bytes) =
            run_case(ScreenshotFormat::Jpeg, true, false, false, false);
        assert_eq!((png_n, jpg_n), (0, 1));
        assert_eq!(s_fmt, Some(ScreenshotFormat::Jpeg));
        assert_eq!(s_bytes.as_deref(), Some(&b"JPEG_PAYLOAD"[..]));
        assert!(c_bytes.is_none());
        assert!(cache_bytes.is_none());
        assert!(!out.copied_to_clipboard);
        assert!(!out.save_failed);
        assert_eq!(out.saved_path, Some(PathBuf::from("saved.jpg")));
        assert_eq!(out.drag_file_path, Some(PathBuf::from("saved.jpg")));
        assert!(out.png_bytes.is_empty());

        // 4. JPEG save + copy: encodes PNG once for clipboard and JPEG once for disk.
        let (out, png_n, jpg_n, s_fmt, s_bytes, c_bytes, cache_bytes) =
            run_case(ScreenshotFormat::Jpeg, true, true, false, false);
        assert_eq!((png_n, jpg_n), (1, 1));
        assert_eq!(s_fmt, Some(ScreenshotFormat::Jpeg));
        assert_eq!(s_bytes.as_deref(), Some(&b"JPEG_PAYLOAD"[..]));
        assert_eq!(c_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert!(cache_bytes.is_none());
        assert!(out.copied_to_clipboard);
        assert!(!out.save_failed);
        assert_eq!(out.saved_path, Some(PathBuf::from("saved.jpg")));
        assert_eq!(out.drag_file_path, Some(PathBuf::from("saved.jpg")));
        assert_eq!(out.png_bytes, b"PNG_PAYLOAD");

        // 5. JPEG save failure fallback (no copy): encodes JPEG once, then falls back to 1 PNG
        // for drag-out cache and gallery persistence.
        let (out, png_n, jpg_n, s_fmt, _, c_bytes, cache_bytes) =
            run_case(ScreenshotFormat::Jpeg, true, false, true, false);
        assert_eq!((png_n, jpg_n), (1, 1));
        assert_eq!(s_fmt, Some(ScreenshotFormat::Jpeg));
        assert!(c_bytes.is_none());
        assert_eq!(cache_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert!(out.save_failed);
        assert!(out.saved_path.is_none());
        assert_eq!(out.drag_file_path, Some(PathBuf::from("cache.png")));
        assert_eq!(out.png_bytes, b"PNG_PAYLOAD");

        // 6. Pin mode (save_attempted = false, copy_attempted = false, JPEG config):
        // still encodes PNG once for drag cache and gallery fallback.
        let (out, png_n, jpg_n, s_fmt, _, c_bytes, cache_bytes) =
            run_case(ScreenshotFormat::Jpeg, false, false, false, false);
        assert_eq!((png_n, jpg_n), (1, 0));
        assert!(s_fmt.is_none());
        assert!(c_bytes.is_none());
        assert_eq!(cache_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert!(!out.save_failed);
        assert!(out.saved_path.is_none());
        assert_eq!(out.drag_file_path, Some(PathBuf::from("cache.png")));
        assert_eq!(out.png_bytes, b"PNG_PAYLOAD");

        // 7. JPEG save + copy when disk save fails: reuses upfront PNG without encoding PNG twice.
        let (out, png_n, jpg_n, _, _, _, cache_bytes) =
            run_case(ScreenshotFormat::Jpeg, true, true, true, false);
        assert_eq!((png_n, jpg_n), (1, 1));
        assert!(out.copied_to_clipboard);
        assert!(out.save_failed);
        assert_eq!(cache_bytes.as_deref(), Some(&b"PNG_PAYLOAD"[..]));
        assert_eq!(out.drag_file_path, Some(PathBuf::from("cache.png")));

        // 8. PNG encode failure skips disk write and drag cache cleanly.
        let (out, png_n, jpg_n, s_fmt, _, _, cache_bytes) =
            run_case(ScreenshotFormat::Png, true, false, false, true);
        assert_eq!((png_n, jpg_n), (1, 0));
        assert!(s_fmt.is_none());
        assert!(cache_bytes.is_none());
        assert!(out.save_failed);
        assert!(out.saved_path.is_none());
        assert!(out.drag_file_path.is_none());
        assert!(out.png_bytes.is_empty());
    }

    #[test]
    fn lbutton_up_commits_ellipse_line_arrow_mosaic_and_moving_annotation() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 500, 400));

        // 1. Ellipse commit (normal and Shift square lock).
        st.tool = ScreenshotTool::Ellipse;
        let rev0 = st.doc_revision;
        st.on_lbutton_down(0, 140, 140, false);
        st.on_mouse_move(0, 240, 210, false, None);
        let cmd = st.on_lbutton_up(false);
        assert!(cmd.release_capture && cmd.needs_invalidate());
        assert_eq!(st.doc_revision, rev0 + 1);
        let ellipse = st.doc.items().last().expect("ellipse committed");
        assert!(matches!(
            ellipse.kind,
            AnnotationKind::Ellipse { rect } if rect == RectI32::new(140, 140, 100, 70)
        ));

        // 2. Line commit without Shift and with Shift 15-degree angle snapping.
        st.tool = ScreenshotTool::Line;
        let rev1 = st.doc_revision;
        st.on_lbutton_down(0, 150, 250, false);
        st.on_mouse_move(0, 250, 260, false, None);
        st.on_lbutton_up(false);
        assert_eq!(st.doc_revision, rev1 + 1);
        let free_line = st.doc.items().last().expect("free line committed");
        assert!(matches!(
            free_line.kind,
            AnnotationKind::Line { start, end }
                if start == PointF32::new(150.0, 250.0) && end == PointF32::new(250.0, 260.0)
        ));

        let rev2 = st.doc_revision;
        let line_start = PointF32::new(150.0, 280.0);
        let line_drag = PointF32::new(250.0, 290.0);
        let expected_snapped = snap_angle_15deg(line_start, line_drag);
        st.on_lbutton_down(0, 150, 280, true);
        st.on_mouse_move(0, 250, 290, true, None);
        st.on_lbutton_up(true);
        assert_eq!(st.doc_revision, rev2 + 1);
        let snapped_line = st.doc.items().last().expect("snapped line committed");
        assert!(matches!(
            snapped_line.kind,
            AnnotationKind::Line { start, end }
                if start == line_start
                    && (end.x - expected_snapped.x).abs() < 1e-3
                    && (end.y - expected_snapped.y).abs() < 1e-3
        ));

        // 3. Arrow commit (normal and Shift snapped) propagating arrow_style.
        st.tool = ScreenshotTool::Arrow;
        st.arrow_style = ArrowStyle::Double;
        let rev3 = st.doc_revision;
        st.on_lbutton_down(0, 200, 320, false);
        st.on_mouse_move(0, 320, 360, false, None);
        st.on_lbutton_up(false);
        assert_eq!(st.doc_revision, rev3 + 1);
        let arrow = st.doc.items().last().expect("arrow committed");
        assert!(matches!(
            arrow.kind,
            AnnotationKind::Arrow {
                start,
                end,
                style: ArrowStyle::Double
            } if start == PointF32::new(200.0, 320.0) && end == PointF32::new(320.0, 360.0)
        ));

        let rev4 = st.doc_revision;
        let arrow_start = PointF32::new(200.0, 350.0);
        let arrow_drag = PointF32::new(300.0, 360.0);
        let expected_arrow_end = snap_angle_15deg(arrow_start, arrow_drag);
        st.on_lbutton_down(0, 200, 350, true);
        st.on_mouse_move(0, 300, 360, true, None);
        st.on_lbutton_up(true);
        assert_eq!(st.doc_revision, rev4 + 1);
        let snapped_arrow = st.doc.items().last().expect("snapped arrow committed");
        assert!(matches!(
            snapped_arrow.kind,
            AnnotationKind::Arrow { start, end, .. }
                if start == arrow_start
                    && (end.x - expected_arrow_end.x).abs() < 1e-3
                    && (end.y - expected_arrow_end.y).abs() < 1e-3
        ));

        // 4. Mosaic commit increments both doc_revision and mosaic_revision.
        st.tool = ScreenshotTool::Mosaic;
        st.mosaic_mode = MosaicMode::GaussianBlur;
        let rev5 = st.doc_revision;
        let mosaic_rev0 = st.mosaic_revision;
        st.on_lbutton_down(0, 360, 150, false);
        st.on_mouse_move(0, 460, 230, false, None);
        st.on_lbutton_up(false);
        assert_eq!(st.doc_revision, rev5 + 1);
        assert_eq!(st.mosaic_revision, mosaic_rev0 + 1);
        let mosaic = st.doc.items().last().expect("mosaic committed");
        let mosaic_id = mosaic.id;
        assert!(matches!(
            mosaic.kind,
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Rect(r),
                ..
            } if r == RectI32::new(360, 150, 100, 80)
        ));

        // 5. MovingAnnotation commit via Select drag commits modify and supports undo.
        st.tool = ScreenshotTool::Select;
        let mosaic_rev_before_move = st.mosaic_revision;
        let down_cmd = st.on_lbutton_down(0, 410, 190, false);
        assert!(down_cmd.set_capture);
        assert!(matches!(st.drag, DragMode::MovingAnnotation { .. }));
        st.on_mouse_move(0, 440, 215, false, None);
        assert!(st.mosaic_revision > mosaic_rev_before_move);
        let up_cmd = st.on_lbutton_up(false);
        assert!(up_cmd.release_capture && up_cmd.needs_invalidate());
        assert!(matches!(st.drag, DragMode::None));

        let moved = st.doc.get(mosaic_id).expect("mosaic still exists");
        assert!(matches!(
            moved.kind,
            AnnotationKind::Mosaic {
                shape: MosaicShape::Rect(r),
                ..
            } if r == RectI32::new(390, 175, 100, 80)
        ));

        // Undo must revert the committed move back to original position.
        assert!(st.doc.undo());
        let reverted = st.doc.get(mosaic_id).expect("mosaic exists after undo");
        assert!(matches!(
            reverted.kind,
            AnnotationKind::Mosaic {
                shape: MosaicShape::Rect(r),
                ..
            } if r == RectI32::new(360, 150, 100, 80)
        ));
    }

    #[test]
    fn lbutton_down_hits_toolbar_and_subbar_and_all_tooltips_are_localized() {
        let mut st = make_annotating_state(RectI32::new(200, 200, 400, 300));
        let (main_bar, _) = st.compute_toolbar_rects(0).expect("toolbar rect");

        // Click the Rect tool button (index 0) via on_lbutton_down.
        let rect_btn_x = main_bar.x + TOOLBAR_PAD_X + TOOLBAR_BTN_W / 2;
        let rect_btn_y = main_bar.y + TOOLBAR_PAD_Y + TOOLBAR_BTN_H / 2;
        let cmd = st.on_lbutton_down(0, rect_btn_x, rect_btn_y, false);
        assert!(cmd.needs_invalidate());
        assert_eq!(st.tool, ScreenshotTool::Rect);

        // Click the Text tool button via on_lbutton_down, open inline text editor, then click subbar.
        let text_idx = TOOLBAR_ITEMS
            .iter()
            .position(|(a, _)| *a == ToolbarAction::Tool(ScreenshotTool::Text))
            .expect("Text tool in TOOLBAR_ITEMS");
        let text_btn_x = main_bar.x
            + TOOLBAR_PAD_X
            + (text_idx as i32) * (TOOLBAR_BTN_W + TOOLBAR_GAP)
            + TOOLBAR_BTN_W / 2;
        st.on_lbutton_down(0, text_btn_x, rect_btn_y, false);
        assert_eq!(st.tool, ScreenshotTool::Text);

        st.text_edit = Some(InlineTextEditor::new(
            PointF32::new(260.0, 260.0),
            st.style.clone(),
        ));
        let (_, sub_bar) = st.compute_toolbar_rects(0).expect("toolbar with subbar");
        let sub = sub_bar.expect("subbar visible for Text tool");
        let sub_cmd = st.on_lbutton_down(0, sub.x + 12 + 10, sub.y + sub.height / 2, false);
        assert!(sub_cmd.needs_invalidate());
        assert!(sub_cmd.update_ime);
        assert_eq!(st.style.font_size, 15.0);

        // Verify all 20 ToolbarAction variants have non-empty, expected localized tooltips.
        let expected_tooltips: &[(ToolbarAction, &str, &str)] = &[
            (
                ToolbarAction::Tool(ScreenshotTool::Rect),
                "矩形 (1)",
                "Rect (1)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Ellipse),
                "椭圆 (2)",
                "Ellipse (2)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Arrow),
                "箭头 (3)",
                "Arrow (3)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Line),
                "直线 (4)",
                "Line (4)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Freehand),
                "画笔 (5)",
                "Pen (5)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Highlighter),
                "荧光笔 (6)",
                "Highlighter (6)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Mosaic),
                "马赛克/模糊 (7)",
                "Mosaic/Blur (7)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Text),
                "文字 (8)",
                "Text (8)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::StepBadge),
                "序号标注 (9)",
                "Step Badge (9)",
            ),
            (
                ToolbarAction::Tool(ScreenshotTool::Select),
                "选择",
                "Select",
            ),
            (ToolbarAction::Undo, "撤销 (Ctrl+Z)", "Undo (Ctrl+Z)"),
            (ToolbarAction::Redo, "重做 (Ctrl+Y)", "Redo (Ctrl+Y)"),
            (
                ToolbarAction::Beautify,
                "美化套壳 (B / Shift+B)",
                "Beautify (B / Shift+B)",
            ),
            (
                ToolbarAction::PrivacyRedact,
                "一键隐私打码 (R)",
                "Privacy Redact (R)",
            ),
            (ToolbarAction::Ocr, "提取文字/二维码 (O)", "OCR / QR (O)"),
            (
                ToolbarAction::ScrollCapture,
                "滚动长截图 (L)",
                "Scroll Capture (L)",
            ),
            (ToolbarAction::Pin, "桌面贴图 (P)", "Pin to Screen (P)"),
            (ToolbarAction::Save, "保存文件 (Ctrl+S)", "Save (Ctrl+S)"),
            (ToolbarAction::Cancel, "取消 (Esc)", "Cancel (Esc)"),
            (ToolbarAction::Done, "完成复制 (Enter)", "Finish (Enter)"),
        ];
        assert_eq!(expected_tooltips.len(), 20);
        for &(action, zh, en) in expected_tooltips {
            let got_zh = toolbar_tooltip(action, UiLanguage::Zh);
            let got_en = toolbar_tooltip(action, UiLanguage::En);
            assert!(!got_zh.is_empty());
            assert!(!got_en.is_empty());
            assert_eq!(got_zh, zh);
            assert_eq!(got_en, en);
        }
    }

    #[test]
    fn mosaic_brush_toggle_previews_commits_and_rasterizes_freehand_strokes() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 400, 300));
        st.tool = ScreenshotTool::Mosaic;
        assert_eq!(st.mosaic_shape_mode, MosaicShapeMode::Rect);

        let (_, sub) = st.compute_toolbar_rects(0).unwrap();
        let sub = sub.unwrap();
        let pills = st.subbar_pills(sub);
        let shape_pill = pills
            .iter()
            .find(|p| p.kind == SubbarPillKind::MosaicShape)
            .expect("mosaic subbar should include Rect/Brush toggle");
        assert_eq!(shape_pill.label, "Rect");
        assert!(!shape_pill.active);

        // Toggle Mosaic shape to Brush.
        assert!(st.handle_subbar_click(
            0,
            shape_pill.rect.x + shape_pill.rect.width / 2,
            shape_pill.rect.y + shape_pill.rect.height / 2,
        ));
        assert_eq!(st.mosaic_shape_mode, MosaicShapeMode::Brush);
        let pills_after = st.subbar_pills(sub);
        let brush_pill = pills_after
            .iter()
            .find(|p| p.kind == SubbarPillKind::MosaicShape)
            .unwrap();
        assert_eq!(brush_pill.label, "Brush");
        assert!(brush_pill.active);

        // Drag a curved freehand mosaic brush stroke.
        let mrev0 = st.mosaic_revision;
        let down = st.on_lbutton_down(0, 140, 140, false);
        assert!(down.set_capture && down.needs_invalidate());
        assert!(st.mosaic_revision > mrev0);

        let mrev1 = st.mosaic_revision;
        st.on_mouse_move(0, 160, 150, false, None);
        st.on_mouse_move(0, 185, 175, false, None);
        assert!(st.mosaic_revision > mrev1);

        // Live preview emits MosaicShape::Brush with collected points.
        let preview = st.build_preview_annotation(false).unwrap();
        assert!(matches!(
            &preview.kind,
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(pts),
                ..
            } if pts.len() == 3
        ));

        // Release commits the brush stroke and bumps revisions.
        let up = st.on_lbutton_up(false);
        assert!(up.release_capture && up.needs_invalidate());
        assert_eq!(st.doc.items().len(), 1);
        assert!(matches!(
            &st.doc.items()[0].kind,
            AnnotationKind::Mosaic {
                shape: MosaicShape::Brush(pts),
                ..
            } if pts.len() == 3
        ));

        // Verify compositor rasterizes the committed MosaicShape::Brush onto a test frame.
        let w = 100u32;
        let h = 100u32;
        let mut base = vec![0u8; (w * h * 4) as usize];
        for y in 0..h {
            for x in 0..w {
                let off = ((y * w + x) * 4) as usize;
                base[off] = ((x * 5) % 256) as u8;
                base[off + 1] = ((y * 7) % 256) as u8;
                base[off + 2] = (((x + y) * 3) % 256) as u8;
                base[off + 3] = 255;
            }
        }
        let out =
            crate::compositor::apply_mosaic_annotations(&base, w, h, (100, 100), st.doc.items());
        assert_ne!(out, base, "brush mosaic stroke must modify masked pixels");

        // Capture-lost during an active brush drag bumps mosaic_revision to clear live preview.
        st.on_lbutton_down(0, 200, 200, false);
        let mrev_before_lost = st.mosaic_revision;
        let lost = st.on_capture_lost();
        assert!(lost.needs_invalidate());
        assert!(st.mosaic_revision > mrev_before_lost);
    }

    #[test]
    fn double_click_text_reopens_inline_editor_while_empty_space_still_finishes() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 400, 300));
        let mut text_style = st.style.clone();
        text_style.font_size = 20.0;
        let text_id = st.doc.add(
            AnnotationKind::Text {
                pos: PointF32::new(150.0, 150.0),
                content: "Hello".into(),
            },
            text_style.clone(),
        );
        st.tool = ScreenshotTool::Select;

        // Double-clicking placed text reopens InlineTextEditor in place without finishing capture.
        let dbl = st.on_lbutton_dblclk(0, 165, 162);
        assert!(dbl.effect.is_none());
        assert!(dbl.update_ime && dbl.needs_invalidate());
        assert_eq!(st.doc.selected_id(), Some(text_id));
        let te = st.text_edit.as_ref().expect("inline editor should open");
        assert_eq!(te.editing_id, Some(text_id));
        assert_eq!(te.content, "Hello");
        assert_eq!(te.pos, PointF32::new(150.0, 150.0));

        // Edit text and commit via Ctrl+Enter.
        st.on_char(b'!' as u32, false);
        let commit_cmd = st.on_char(0x0D, true);
        assert!(commit_cmd.needs_invalidate());
        assert!(st.text_edit.is_none());
        assert_eq!(st.doc.items().len(), 1);
        assert_eq!(
            st.doc.get(text_id).unwrap().kind,
            AnnotationKind::Text {
                pos: PointF32::new(150.0, 150.0),
                content: "Hello!".into(),
            }
        );

        // Ctrl+Z undoes the text edit; Ctrl+Y redoes it.
        st.on_key_down(
            OverlayKey::Char(b'Z'),
            OverlayModifiers {
                ctrl: true,
                shift: false,
            },
        );
        assert_eq!(
            st.doc.get(text_id).unwrap().kind,
            AnnotationKind::Text {
                pos: PointF32::new(150.0, 150.0),
                content: "Hello".into(),
            }
        );
        st.on_key_down(
            OverlayKey::Char(b'Y'),
            OverlayModifiers {
                ctrl: true,
                shift: false,
            },
        );
        assert_eq!(
            st.doc.get(text_id).unwrap().kind,
            AnnotationKind::Text {
                pos: PointF32::new(150.0, 150.0),
                content: "Hello!".into(),
            }
        );

        // Double-clicking empty canvas inside selection in Select mode still finishes capture.
        let finish_cmd = st.on_lbutton_dblclk(0, 420, 350);
        assert_eq!(
            finish_cmd.effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false,
            })
        );
    }

    #[test]
    fn resizing_annotation_handles_commits_single_undo_step_for_shapes_and_endpoints() {
        let mut st = make_annotating_state(RectI32::new(50, 50, 600, 500));
        st.tool = ScreenshotTool::Select;

        // 1. Rect corner handle resize.
        let rect_id = st.doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(100, 100, 80, 60),
            },
            st.style.clone(),
        );
        st.doc.set_selected(Some(rect_id));

        // Grab BottomRight corner at (180, 160).
        let down = st.on_lbutton_down(0, 180, 160, false);
        assert!(down.set_capture);
        assert!(matches!(
            st.drag,
            DragMode::ResizingAnnotation {
                handle: AnnotationHandle::BottomRight,
                ..
            }
        ));
        st.on_mouse_move(0, 220, 200, false, None);
        st.on_mouse_move(0, 260, 220, false, None);
        let up = st.on_lbutton_up(false);
        assert!(up.release_capture && up.needs_invalidate());
        assert_eq!(
            st.doc.get(rect_id).unwrap().kind,
            AnnotationKind::Rect {
                rect: RectI32::new(100, 100, 160, 120),
            }
        );

        // Single undo restores the original rectangle in one step.
        assert!(st.doc.undo());
        assert_eq!(
            st.doc.get(rect_id).unwrap().kind,
            AnnotationKind::Rect {
                rect: RectI32::new(100, 100, 80, 60),
            }
        );

        // 2. Rectangular Mosaic handle resize bumps mosaic_revision live.
        let mosaic_id = st.doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Rect(RectI32::new(200, 200, 50, 50)),
                intensity: 12.0,
            },
            st.style.clone(),
        );
        st.doc.set_selected(Some(mosaic_id));
        let mrev_before = st.mosaic_revision;
        st.on_lbutton_down(0, 250, 250, false);
        st.on_mouse_move(0, 290, 280, false, None);
        assert!(st.mosaic_revision > mrev_before);
        st.on_lbutton_up(false);
        assert_eq!(
            st.doc.get(mosaic_id).unwrap().kind,
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Rect(RectI32::new(200, 200, 90, 80)),
                intensity: 12.0,
            }
        );

        // 3. StepBadge tail handle retarget.
        let badge_id = st.doc.add_step_badge(
            PointF32::new(300.0, 120.0),
            Some(PointF32::new(340.0, 140.0)),
            st.style.clone(),
        );
        st.doc.set_selected(Some(badge_id));
        st.on_lbutton_down(0, 340, 140, false);
        assert!(matches!(
            st.drag,
            DragMode::ResizingAnnotation {
                handle: AnnotationHandle::StepTail,
                ..
            }
        ));
        st.on_mouse_move(0, 360, 110, false, None);
        st.on_lbutton_up(false);
        assert!(matches!(
            st.doc.get(badge_id).unwrap().kind,
            AnnotationKind::StepBadge {
                tail: Some(t),
                ..
            } if t == PointF32::new(360.0, 110.0)
        ));
    }

    #[test]
    fn contextual_subbar_in_select_mode_restyles_selected_annotations_with_undo() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 500, 350));
        st.tool = ScreenshotTool::Select;
        assert!(!st.has_subbar());

        let rect_id = st.doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(150, 150, 100, 80),
            },
            st.style.clone(),
        );
        // Selecting the Rect in Select mode reveals the contextual subbar.
        st.doc.set_selected(Some(rect_id));
        assert!(st.has_subbar());
        assert_eq!(st.subbar_context_tool(), ScreenshotTool::Rect);

        let (_, sub) = st.compute_toolbar_rects(0).unwrap();
        let sub = sub.expect("contextual subbar should appear for selected Rect");
        let pills = st.subbar_pills(sub);
        let dashed_pill = pills
            .iter()
            .find(|p| p.kind == SubbarPillKind::Dashed)
            .expect("Rect subbar exposes Dashed toggle");
        let rounded_pill = pills
            .iter()
            .find(|p| p.kind == SubbarPillKind::CornerRadius)
            .expect("Rect subbar exposes CornerRadius toggle");

        // Toggle dashed and rounded corners on the selected Rect.
        assert!(st.handle_subbar_click(
            0,
            dashed_pill.rect.x + dashed_pill.rect.width / 2,
            dashed_pill.rect.y + dashed_pill.rect.height / 2,
        ));
        assert!(st.doc.get(rect_id).unwrap().style.dashed);

        assert!(st.handle_subbar_click(
            0,
            rounded_pill.rect.x + rounded_pill.rect.width / 2,
            rounded_pill.rect.y + rounded_pill.rect.height / 2,
        ));
        assert_eq!(
            st.doc.get(rect_id).unwrap().style.corner_radius,
            ROUNDED_CORNER_RADIUS
        );

        // Undo reverts corner radius, then dashed.
        assert!(st.doc.undo());
        assert_eq!(st.doc.get(rect_id).unwrap().style.corner_radius, 0.0);
        assert!(st.doc.get(rect_id).unwrap().style.dashed);
        assert!(st.doc.undo());
        assert!(!st.doc.get(rect_id).unwrap().style.dashed);

        // Selecting a Text item in Select mode lets stroke dots update font_size live.
        let text_id = st.doc.add(
            AnnotationKind::Text {
                pos: PointF32::new(200.0, 200.0),
                content: "Label".into(),
            },
            AnnotationStyle::default(),
        );
        st.doc.set_selected(Some(text_id));
        assert_eq!(st.subbar_context_tool(), ScreenshotTool::Text);
        let cy = sub.y + sub.height / 2;
        let stroke2_x = sub.x + 12 + 2 * 26 + 10;
        assert!(st.handle_subbar_click(0, stroke2_x, cy));
        assert_eq!(st.doc.get(text_id).unwrap().style.font_size, 28.0);
    }

    #[test]
    fn beautify_preview_plan_caches_until_selection_revision_or_preset_changes() {
        let mut plan = BeautifyPreviewPlan::default();
        let sel_a = RectI32::new(100, 120, 300, 200);
        let opts = BeautifyOptions {
            preset: BeautifyPreset::Sunset,
            ..Default::default()
        };
        let draw_rect = beautify_preview_rect(sel_a, &opts).expect("valid preview rect");
        assert!(draw_rect.width > sel_a.width);
        assert!(draw_rect.height > sel_a.height);
        assert!(draw_rect.x < sel_a.x);
        assert!(draw_rect.y < sel_a.y);

        let key1 = BeautifyPreviewKey {
            selection: sel_a,
            doc_revision: 1,
            preset: BeautifyPreset::Sunset,
        };
        assert!(plan.needs_rebuild(key1, false));
        plan.commit(key1, draw_rect);
        assert_eq!(plan.cached_key(), Some(key1));
        assert_eq!(plan.draw_rect(), Some(draw_rect));

        // Same key with existing bitmap -> cache hit (no rebuild).
        assert!(!plan.needs_rebuild(key1, true));
        // Missing bitmap (e.g. device lost) -> rebuild.
        assert!(plan.needs_rebuild(key1, false));

        // Selection bounds change -> rebuild.
        let key_sel = BeautifyPreviewKey {
            selection: RectI32::new(100, 120, 320, 200),
            ..key1
        };
        assert!(plan.needs_rebuild(key_sel, true));

        // Document revision change -> rebuild.
        let key_rev = BeautifyPreviewKey {
            doc_revision: 2,
            ..key1
        };
        assert!(plan.needs_rebuild(key_rev, true));

        // Preset change -> rebuild.
        let key_preset = BeautifyPreviewKey {
            preset: BeautifyPreset::Ocean,
            ..key1
        };
        assert!(plan.needs_rebuild(key_preset, true));

        // Reset clears cached key and draw rect.
        plan.reset();
        assert!(plan.cached_key().is_none());
        assert!(plan.draw_rect().is_none());
    }

    #[test]
    fn beautify_preview_export_cache_hits_on_matching_key_and_invalidates_on_change() {
        let mut plan = BeautifyPreviewPlan::default();
        let sel = RectI32::new(40, 60, 120, 80);
        let opts = BeautifyOptions {
            preset: BeautifyPreset::Sunset,
            ..Default::default()
        };
        let draw_rect = beautify_preview_rect(sel, &opts).expect("valid preview rect");
        let key = BeautifyPreviewKey {
            selection: sel,
            doc_revision: 3,
            preset: BeautifyPreset::Sunset,
        };

        let raw_flattened = vec![200u8; (120 * 80 * 4) as usize];
        let (bw, bh, framed) =
            crate::beautify::apply_beautify_frame(120, 80, &raw_flattened, &opts);

        // 1. Commit preview with CPU export buffers; non-pin export hits cache with 0 renders.
        plan.commit_with_export(
            key,
            draw_rect,
            CachedBeautifyExport {
                selection_px: sel,
                raw_w: 120,
                raw_h: 80,
                flattened: raw_flattened.clone(),
                beautified_w: bw,
                beautified_h: bh,
                framed: framed.clone(),
            },
        );
        assert!(plan.has_cached_export());

        let mut flatten_calls = 0usize;
        let mut beautify_calls = 0usize;
        let resolved = resolve_beautify_export_with(
            &mut plan,
            true,
            key,
            false,
            || {
                flatten_calls += 1;
                Some((sel, 120, 80, raw_flattened.clone()))
            },
            |w, h, buf, o| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, o)
            },
        )
        .expect("cache hit export");
        assert_eq!(flatten_calls, 0);
        assert_eq!(beautify_calls, 0);
        assert_eq!((resolved.width, resolved.height), (bw, bh));
        assert_eq!(resolved.bgra, framed);
        assert!(resolved.raw_unbeautified.is_none());
        assert!(!plan.has_cached_export());

        // 2. Pin mode cache hit transfers both framed and raw_unbeautified without re-rendering.
        plan.commit_with_export(
            key,
            draw_rect,
            CachedBeautifyExport {
                selection_px: sel,
                raw_w: 120,
                raw_h: 80,
                flattened: raw_flattened.clone(),
                beautified_w: bw,
                beautified_h: bh,
                framed: framed.clone(),
            },
        );
        let pinned = resolve_beautify_export_with(
            &mut plan,
            true,
            key,
            true,
            || {
                flatten_calls += 1;
                Some((sel, 120, 80, raw_flattened.clone()))
            },
            |w, h, buf, o| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, o)
            },
        )
        .expect("pin cache hit export");
        assert_eq!(flatten_calls, 0);
        assert_eq!(beautify_calls, 0);
        assert_eq!(pinned.bgra, framed);
        assert_eq!(
            pinned.raw_unbeautified,
            Some((120, 80, raw_flattened.clone()))
        );

        // 3. Key changes: selection moved or doc_revision incremented invalidates both tiers
        //    and rebuilds cleanly; preset-only change reuses Tier 1 flattened pixels with 0
        //    additional flatten_fn calls and only re-runs beautify_fn.
        let changed_keys = [
            (
                BeautifyPreviewKey {
                    selection: RectI32::new(50, 60, 120, 80),
                    ..key
                },
                true,
            ),
            (
                BeautifyPreviewKey {
                    doc_revision: 4,
                    ..key
                },
                true,
            ),
            (
                BeautifyPreviewKey {
                    preset: BeautifyPreset::Ocean,
                    ..key
                },
                false,
            ),
        ];
        for (changed, expect_reflattened) in changed_keys {
            plan.commit_with_export(
                key,
                draw_rect,
                CachedBeautifyExport {
                    selection_px: sel,
                    raw_w: 120,
                    raw_h: 80,
                    flattened: raw_flattened.clone(),
                    beautified_w: bw,
                    beautified_h: bh,
                    framed: framed.clone(),
                },
            );
            let prev_flat = flatten_calls;
            let prev_beaut = beautify_calls;
            let rebuilt = resolve_beautify_export_with(
                &mut plan,
                true,
                changed,
                true,
                || {
                    flatten_calls += 1;
                    Some((changed.selection, 120, 80, raw_flattened.clone()))
                },
                |w, h, buf, o| {
                    beautify_calls += 1;
                    crate::beautify::apply_beautify_frame(w, h, buf, o)
                },
            )
            .expect("rebuilt export");
            assert_eq!(
                flatten_calls,
                prev_flat + usize::from(expect_reflattened),
                "unexpected flatten count for {changed:?}"
            );
            assert_eq!(beautify_calls, prev_beaut + 1);
            assert_eq!(rebuilt.selection_px, changed.selection);
            assert_eq!(
                rebuilt.raw_unbeautified,
                Some((120, 80, raw_flattened.clone()))
            );
            assert!(!plan.has_cached_export());
            assert!(!plan.has_cached_flattened());
        }

        // 4. Stale invalidation during deferred drag preserves Tier 1 on preset-only change
        //    and drops both tiers on doc_revision/selection change.
        plan.commit_with_export(
            key,
            draw_rect,
            CachedBeautifyExport {
                selection_px: sel,
                raw_w: 120,
                raw_h: 80,
                flattened: raw_flattened.clone(),
                beautified_w: bw,
                beautified_h: bh,
                framed: framed.clone(),
            },
        );
        plan.invalidate_export_if_stale(key);
        assert!(plan.has_cached_export());
        assert!(plan.has_cached_flattened());
        plan.invalidate_export_if_stale(BeautifyPreviewKey {
            preset: BeautifyPreset::Ocean,
            ..key
        });
        assert!(!plan.has_cached_export());
        assert!(plan.has_cached_flattened());
        plan.invalidate_export_if_stale(BeautifyPreviewKey {
            doc_revision: 99,
            ..key
        });
        assert!(!plan.has_cached_export());
        assert!(!plan.has_cached_flattened());

        plan.commit_with_export(
            key,
            draw_rect,
            CachedBeautifyExport {
                selection_px: sel,
                raw_w: 120,
                raw_h: 80,
                flattened: raw_flattened.clone(),
                beautified_w: bw,
                beautified_h: bh,
                framed: framed.clone(),
            },
        );
        // 5. Turning beautify off clears any cached export and returns raw flattened pixels.
        let prev_flat = flatten_calls;
        let prev_beaut = beautify_calls;
        let plain = resolve_beautify_export_with(
            &mut plan,
            false,
            key,
            false,
            || {
                flatten_calls += 1;
                Some((sel, 120, 80, raw_flattened.clone()))
            },
            |w, h, buf, o| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, o)
            },
        )
        .expect("unbeautified export");
        assert_eq!(flatten_calls, prev_flat + 1);
        assert_eq!(beautify_calls, prev_beaut);
        assert_eq!((plain.width, plain.height), (120, 80));
        assert_eq!(plain.bgra, raw_flattened);
        assert!(plain.raw_unbeautified.is_none());
        assert!(!plan.has_cached_export());
        assert!(!plan.has_cached_flattened());

        plan.commit_with_export(
            key,
            draw_rect,
            CachedBeautifyExport {
                selection_px: sel,
                raw_w: 120,
                raw_h: 80,
                flattened: raw_flattened,
                beautified_w: bw,
                beautified_h: bh,
                framed,
            },
        );
        plan.reset();
        assert!(!plan.has_cached_export());
        assert!(!plan.has_cached_flattened());
    }

    #[test]
    fn beautify_preview_plan_two_tier_sync_reuses_flattened_on_preset_switch_and_invalidates_on_edit()
     {
        let mut plan = BeautifyPreviewPlan::default();
        let mut bitmap: Option<(u32, u32, Vec<u8>)> = None;
        let sel = RectI32::new(100, 120, 128, 96);
        let frame_origin = (0, 0);
        let raw_rev1 = vec![0xAAu8; (128 * 96 * 4) as usize];
        let raw_rev2 = vec![0x55u8; (128 * 96 * 4) as usize];

        let mut flatten_calls = 0usize;
        let mut beautify_calls = 0usize;
        let mut upload_calls = 0usize;

        // 1. Initial sync populates both Tier 1 (flattened) and Tier 2 (framed + bitmap).
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            Some(sel),
            frame_origin,
            1,
            BeautifyPreset::Sunset,
            false,
            true,
            |r| {
                flatten_calls += 1;
                Some((r, 128, 96, raw_rev1.clone()))
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> {
                upload_calls += 1;
                Ok((w, h, framed.to_vec()))
            },
        );
        assert_eq!((flatten_calls, beautify_calls, upload_calls), (1, 1, 1));
        assert!(bitmap.is_some());
        assert!(plan.has_cached_flattened());
        assert!(plan.has_cached_export());

        // 2. Identical key is a complete no-op.
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            Some(sel),
            frame_origin,
            1,
            BeautifyPreset::Sunset,
            false,
            true,
            |_| {
                flatten_calls += 1;
                None
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> {
                upload_calls += 1;
                Ok((w, h, framed.to_vec()))
            },
        );
        assert_eq!((flatten_calls, beautify_calls, upload_calls), (1, 1, 1));

        // 3. Cycling Shift+B presets keeps Tier 1 and triggers 0 flatten_fn calls.
        for preset in [
            BeautifyPreset::Ocean,
            BeautifyPreset::Lavender,
            BeautifyPreset::Graphite,
            BeautifyPreset::Sunset,
        ] {
            let expected = crate::beautify::apply_beautify_frame(
                128,
                96,
                &raw_rev1,
                &BeautifyOptions {
                    preset,
                    ..Default::default()
                },
            );
            sync_beautify_preview_with(
                &mut plan,
                &mut bitmap,
                true,
                Some(sel),
                frame_origin,
                1,
                preset,
                false,
                true,
                |_| {
                    flatten_calls += 1;
                    panic!("preset switch must not invoke flatten_fn");
                },
                |w, h, buf, opts| {
                    beautify_calls += 1;
                    crate::beautify::apply_beautify_frame(w, h, buf, opts)
                },
                |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> {
                    upload_calls += 1;
                    Ok((w, h, framed.to_vec()))
                },
            );
            assert_eq!(bitmap.as_ref(), Some(&expected));
            assert!(plan.has_cached_flattened());
            assert!(plan.has_cached_export());
        }
        assert_eq!(flatten_calls, 1);
        assert_eq!(beautify_calls, 5);
        assert_eq!(upload_calls, 5);

        // 4. Deferred rebuild on preset change drops Tier 2 but retains Tier 1 for export reuse.
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            Some(sel),
            frame_origin,
            1,
            BeautifyPreset::Ocean,
            true,
            true,
            |_| {
                flatten_calls += 1;
                None
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> {
                upload_calls += 1;
                Ok((w, h, framed.to_vec()))
            },
        );
        assert!(plan.has_cached_flattened());
        assert!(!plan.has_cached_export());

        // Non-pin export with Tier 1 hit only runs beautify_fn (0 flatten_fn calls).
        let export_key = BeautifyPreviewKey {
            selection: sel,
            doc_revision: 1,
            preset: BeautifyPreset::Ocean,
        };
        let expected_ocean = crate::beautify::apply_beautify_frame(
            128,
            96,
            &raw_rev1,
            &BeautifyOptions {
                preset: BeautifyPreset::Ocean,
                ..Default::default()
            },
        );
        let resolved = resolve_beautify_export_with(
            &mut plan,
            true,
            export_key,
            false,
            || {
                flatten_calls += 1;
                panic!("Tier 1 hit must not call flatten_fn");
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
        )
        .expect("tier1-only export");
        assert_eq!(flatten_calls, 1);
        assert_eq!(beautify_calls, 6);
        assert_eq!(
            (resolved.width, resolved.height, resolved.bgra),
            expected_ocean
        );
        assert!(resolved.raw_unbeautified.is_none());

        // 5. Editing annotations (doc_revision change) invalidates both tiers and reflattens.
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            Some(sel),
            frame_origin,
            2,
            BeautifyPreset::Sunset,
            false,
            true,
            |r| {
                flatten_calls += 1;
                Some((r, 128, 96, raw_rev2.clone()))
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> {
                upload_calls += 1;
                Ok((w, h, framed.to_vec()))
            },
        );
        assert_eq!(flatten_calls, 2);
        assert_eq!(beautify_calls, 7);
        assert_eq!(upload_calls, 6);

        // 6. Upload failure on preset switch preserves Tier 1 without committing Tier 2.
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            Some(sel),
            frame_origin,
            2,
            BeautifyPreset::Ocean,
            false,
            true,
            |_| {
                flatten_calls += 1;
                panic!("Tier 1 still valid on preset switch");
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
            |_, _, _| -> Result<(u32, u32, Vec<u8>), ()> {
                upload_calls += 1;
                Err(())
            },
        );
        assert_eq!(flatten_calls, 2);
        assert!(plan.has_cached_flattened());
        assert!(!plan.has_cached_export());
        assert_eq!(
            plan.cached_key().map(|k| k.preset),
            Some(BeautifyPreset::Sunset)
        );

        // 7. Selection change invalidates both tiers and reflattens.
        let sel2 = RectI32::new(110, 120, 128, 96);
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            Some(sel2),
            frame_origin,
            2,
            BeautifyPreset::Ocean,
            false,
            true,
            |r| {
                flatten_calls += 1;
                Some((r, 128, 96, raw_rev2.clone()))
            },
            |w, h, buf, opts| {
                beautify_calls += 1;
                crate::beautify::apply_beautify_frame(w, h, buf, opts)
            },
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> {
                upload_calls += 1;
                Ok((w, h, framed.to_vec()))
            },
        );
        assert_eq!(flatten_calls, 3);
        assert!(plan.has_cached_export());

        // 8. Disabling beautify or clearing selection frees both tiers and the bitmap.
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            false,
            Some(sel2),
            frame_origin,
            2,
            BeautifyPreset::Ocean,
            false,
            true,
            |_| None,
            crate::beautify::apply_beautify_frame,
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> { Ok((w, h, framed.to_vec())) },
        );
        assert!(bitmap.is_none());
        assert!(!plan.has_cached_flattened());
        assert!(!plan.has_cached_export());
        assert!(plan.draw_rect().is_none());

        // 9. Clearing selection also resets both tiers.
        plan.commit_with_export(
            export_key,
            RectI32::new(0, 0, 100, 100),
            CachedBeautifyExport {
                selection_px: sel,
                raw_w: 128,
                raw_h: 96,
                flattened: raw_rev1,
                beautified_w: expected_ocean.0,
                beautified_h: expected_ocean.1,
                framed: expected_ocean.2,
            },
        );
        bitmap = Some((1, 1, vec![0; 4]));
        sync_beautify_preview_with(
            &mut plan,
            &mut bitmap,
            true,
            None,
            frame_origin,
            2,
            BeautifyPreset::Ocean,
            false,
            true,
            |_| None,
            crate::beautify::apply_beautify_frame,
            |w, h, framed| -> Result<(u32, u32, Vec<u8>), ()> { Ok((w, h, framed.to_vec())) },
        );
        assert!(bitmap.is_none());
        assert!(!plan.has_cached_flattened());
        assert!(!plan.has_cached_export());
    }

    #[test]
    fn stitched_review_state_viewport_scrolling_and_bounded_slice_extraction() {
        let mon = RectI32::new(0, 0, 1920, 1080);
        let vp = StitchedReviewState::compute_viewport_rect(mon, 800, 16_384);
        assert_eq!(vp.width, 800);
        assert!(vp.height < 1080 && vp.height >= 800);
        assert!(vp.x >= mon.x && vp.right() <= mon.right());

        let mut sr = StitchedReviewState {
            origin_selection: RectI32::new(100, 100, 800, 600),
            image_width: 800,
            image_height: 16_384,
            viewport_rect: vp,
            scroll_y: 0,
            frames_merged: 20,
            was_hdr_tonemapped: false,
        };
        assert_eq!(sr.max_scroll_y(), 16_384 - vp.height);
        assert_eq!(sr.scroll_percent(), 0);
        assert!(sr.scrollbar_thumb_rect().is_some());

        assert!(sr.scroll_by(500));
        assert_eq!(sr.scroll_y, 500);
        assert!(!sr.scroll_to(500));
        assert!(sr.scroll_to(999_999));
        assert_eq!(sr.scroll_y, sr.max_scroll_y());
        assert_eq!(sr.scroll_percent(), 100);
        let vis = sr.visible_image_rect();
        assert_eq!(vis.y, sr.max_scroll_y());
        assert_eq!(vis.height, vp.height);

        // Non-scrollable short image has no scrollbar thumb and 100% progress
        let short_vp = StitchedReviewState::compute_viewport_rect(mon, 400, 300);
        let short_sr = StitchedReviewState {
            origin_selection: RectI32::new(0, 0, 400, 300),
            image_width: 400,
            image_height: 300,
            viewport_rect: short_vp,
            scroll_y: 0,
            frames_merged: 1,
            was_hdr_tonemapped: false,
        };
        assert_eq!(short_sr.max_scroll_y(), 0);
        assert_eq!(short_sr.scroll_percent(), 100);
        assert!(short_sr.scrollbar_thumb_rect().is_none());

        // Bounded viewport slice extraction copies exact scrolled rows & applies mosaic in image space
        let img_w = 32u32;
        let img_h = 120u32;
        let mut src = vec![0u8; (img_w * img_h * 4) as usize];
        for y in 0..img_h {
            for x in 0..img_w {
                let off = ((y * img_w + x) * 4) as usize;
                src[off] = (y as u8).wrapping_mul(2);
                src[off + 1] = x as u8;
                src[off + 2] = 200;
                src[off + 3] = 255;
            }
        }
        let plain_slice = extract_stitched_viewport_slice(&src, img_w, img_h, 40, 32, 24, &[]);
        assert_eq!(plain_slice.len(), 32 * 24 * 4);
        // Row 0 of slice corresponds to image row 40 (B = 80)
        assert_eq!(plain_slice[0], 80);

        let mut doc = AnnotationDocument::new();
        doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(0, 40, 32, 24)),
                intensity: 8.0,
            },
            AnnotationStyle::default(),
        );
        let mosaic_slice =
            extract_stitched_viewport_slice(&src, img_w, img_h, 40, 32, 24, doc.items());
        assert_eq!(mosaic_slice.len(), 32 * 24 * 4);
        assert_ne!(mosaic_slice, plain_slice);

        // Guard checks on empty / truncated buffers
        assert!(extract_stitched_viewport_slice(&[], img_w, img_h, 0, 32, 24, &[]).is_empty());
        assert!(extract_stitched_viewport_slice(&src, 0, img_h, 0, 32, 24, &[]).is_empty());
    }

    #[test]
    fn stitched_viewport_slice_skips_offscreen_mosaics_and_matches_full_reference_across_scrolls() {
        let img_w = 64u32;
        let img_h = 200u32;
        let mut src = vec![0u8; (img_w * img_h * 4) as usize];
        for y in 0..img_h {
            for x in 0..img_w {
                let off = ((y * img_w + x) * 4) as usize;
                src[off] = ((x * 5 + y * 3) & 0xFF) as u8;
                src[off + 1] = ((x * 7 + y * 11) & 0xFF) as u8;
                src[off + 2] = ((x * 13 + y * 2) & 0xFF) as u8;
                src[off + 3] = 255;
            }
        }

        // Mosaics strictly above [48..96) and strictly below [48..96).
        let mut offscreen_doc = AnnotationDocument::new();
        offscreen_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(4, 4, 40, 24)),
                intensity: 8.0,
            },
            AnnotationStyle::default(),
        );
        offscreen_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(vec![
                    PointF32::new(12.0, 148.0),
                    PointF32::new(48.0, 168.0),
                ]),
                intensity: 10.0,
            },
            AnnotationStyle {
                stroke_width: 4.0,
                ..Default::default()
            },
        );

        for vp_w in [img_w, 40] {
            let plain = extract_stitched_viewport_slice(&src, img_w, img_h, 48, vp_w, 48, &[]);
            let with_offscreen = extract_stitched_viewport_slice(
                &src,
                img_w,
                img_h,
                48,
                vp_w,
                48,
                offscreen_doc.items(),
            );
            assert_eq!(
                with_offscreen, plain,
                "off-screen mosaics must not alter viewport pixels (vp_w={vp_w})"
            );
        }

        // Add a middle visible mosaic and verify scrolling into/across/out of all mosaics
        // matches full apply_mosaic_annotations reference pixel-for-pixel.
        let mut doc = offscreen_doc;
        doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(10, 60, 36, 30)),
                intensity: 6.0,
            },
            AnnotationStyle::default(),
        );

        for vp_w in [img_w, 40] {
            let vp_h = 48u32;
            for scroll_y in [0, 12, 24, 48, 72, 100, 132, 152] {
                let actual = extract_stitched_viewport_slice(
                    &src,
                    img_w,
                    img_h,
                    scroll_y,
                    vp_w,
                    vp_h,
                    doc.items(),
                );
                let plain =
                    extract_stitched_viewport_slice(&src, img_w, img_h, scroll_y, vp_w, vp_h, &[]);
                let expected = crate::compositor::apply_mosaic_annotations(
                    &plain,
                    vp_w,
                    vp_h,
                    (0, scroll_y),
                    doc.items(),
                );
                assert_eq!(
                    actual, expected,
                    "scroll_y={scroll_y}, vp_w={vp_w} must match full mosaic reference"
                );
            }
        }
    }

    #[test]
    fn stitched_viewport_incremental_mosaic_sync_matches_full_recompute() {
        let img_w = 64u32;
        let img_h = 160u32;
        let mut src = vec![0u8; (img_w * img_h * 4) as usize];
        for y in 0..img_h {
            for x in 0..img_w {
                let off = ((y * img_w + x) * 4) as usize;
                src[off] = ((x * 9 + y * 5) & 0xFF) as u8;
                src[off + 1] = ((x * 3 + y * 13) & 0xFF) as u8;
                src[off + 2] = ((x * 11 + y * 7) & 0xFF) as u8;
                src[off + 3] = 255;
            }
        }

        let scroll_y = 40i32;
        let vw = img_w;
        let vh = 48u32;
        let origin = (0, scroll_y);
        let base_slice = extract_stitched_viewport_slice(&src, img_w, img_h, scroll_y, vw, vh, &[]);
        let mut viewport_bgra = base_slice.clone();
        let mut tracker = MosaicSyncTracker::default();

        // Mirrors StitchedCanvasBuffer::sync_viewport_bitmap's fixed-scroll_y incremental path.
        let sync_incremental = |viewport_bgra: &mut Vec<u8>,
                                tracker: &mut MosaicSyncTracker,
                                items: &[Annotation]|
         -> Option<RectI32> {
            let cur_bounds = crate::compositor::mosaic_annotations_bounds(vw, vh, origin, items);
            let dirty = tracker.plan_dirty_rect(vw, vh, origin, items, cur_bounds);
            let dirty_rect = dirty?;
            if cur_bounds.is_none() {
                // Restore old dirty region directly from base_slice and reset tracker.
                let x0 = dirty_rect.x.clamp(0, vw as i32) as usize;
                let y0 = dirty_rect.y.clamp(0, vh as i32) as usize;
                let x1 = dirty_rect.right().clamp(0, vw as i32) as usize;
                let y1 = dirty_rect.bottom().clamp(0, vh as i32) as usize;
                let stride = (vw as usize) * 4;
                let row_bytes = (x1 - x0) * 4;
                for py in y0..y1 {
                    let off = py * stride + x0 * 4;
                    viewport_bgra[off..off + row_bytes]
                        .copy_from_slice(&base_slice[off..off + row_bytes]);
                }
                tracker.reset();
                return Some(dirty_rect);
            }
            let clamped = crate::compositor::update_mosaic_annotations_region(
                &base_slice,
                viewport_bgra,
                vw,
                vh,
                origin,
                items,
                dirty_rect,
            );
            tracker.commit(cur_bounds, items);
            clamped
        };

        // 1. Off-viewport mosaic produces no dirty rect and leaves pixels untouched.
        let mut items = vec![Annotation {
            id: 1,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(4, 4, 24, 16)),
                intensity: 8.0,
            },
            style: AnnotationStyle::default(),
        }];
        assert_eq!(
            sync_incremental(&mut viewport_bgra, &mut tracker, &items),
            None
        );
        assert_eq!(viewport_bgra, base_slice);

        // 2. Add a visible brush stroke inside [40..88).
        items.push(Annotation {
            id: 2,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(vec![PointF32::new(14.0, 56.0)]),
                intensity: 8.0,
            },
            style: AnnotationStyle {
                stroke_width: 3.0,
                ..Default::default()
            },
        });
        assert!(sync_incremental(&mut viewport_bgra, &mut tracker, &items).is_some());
        assert_eq!(
            viewport_bgra,
            extract_stitched_viewport_slice(&src, img_w, img_h, scroll_y, vw, vh, &items)
        );

        // 3. Append brush points -> compact dirty rect and pixel-exact result.
        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Brush(pts),
            ..
        } = &mut items[1].kind
        {
            pts.push(PointF32::new(44.0, 62.0));
        }
        let d_first_seg = sync_incremental(&mut viewport_bgra, &mut tracker, &items).unwrap();
        assert_eq!(
            viewport_bgra,
            extract_stitched_viewport_slice(&src, img_w, img_h, scroll_y, vw, vh, &items)
        );

        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Brush(pts),
            ..
        } = &mut items[1].kind
        {
            pts.push(PointF32::new(48.0, 64.0));
        }
        let d_small_seg = sync_incremental(&mut viewport_bgra, &mut tracker, &items).unwrap();
        assert!(
            d_small_seg.width < d_first_seg.width,
            "expected compact segment dirty rect {d_small_seg:?} < {d_first_seg:?}"
        );
        assert_eq!(
            viewport_bgra,
            extract_stitched_viewport_slice(&src, img_w, img_h, scroll_y, vw, vh, &items)
        );

        // 4. Translating the visible mosaic restores old pixels and updates new region.
        items[1].translate(6.0, 8.0);
        assert!(sync_incremental(&mut viewport_bgra, &mut tracker, &items).is_some());
        assert_eq!(
            viewport_bgra,
            extract_stitched_viewport_slice(&src, img_w, img_h, scroll_y, vw, vh, &items)
        );

        // 5. Removing the last visible mosaic restores old bounds cleanly back to base_slice.
        items.pop();
        assert!(sync_incremental(&mut viewport_bgra, &mut tracker, &items).is_some());
        assert_eq!(
            viewport_bgra, base_slice,
            "deleting last visible mosaic must restore original viewport pixels"
        );
        // Subsequent sync with only the off-viewport mosaic is a no-op.
        assert_eq!(
            sync_incremental(&mut viewport_bgra, &mut tracker, &items),
            None
        );
    }

    #[test]
    fn overlay_post_stitch_review_supports_panning_annotations_and_all_actions() {
        let mut st = OverlayInteractionState::new(
            vec![RectI32::new(0, 0, 1920, 1080)],
            0,
            (500, 400),
            ScreenshotConfig::default(),
            UiLanguage::En,
        );
        let enter_cmd =
            st.enter_stitched_review(RectI32::new(200, 100, 600, 500), 600, 3200, 6, true);
        assert!(enter_cmd.needs_invalidate() && enter_cmd.arm_toast_timer);
        assert!(st.is_stitched_review());
        assert_eq!(st.state, ScreenshotSessionState::Annotating);
        assert!(st.status_toast.as_deref().unwrap().contains("3200"));

        let vp = st.stitched_review.unwrap().viewport_rect;

        // Scroll via mouse wheel, keyboard keys, and Select-tool drag panning
        let wcmd = st.on_mouse_wheel(-120);
        assert!(wcmd.needs_invalidate());
        let y_after_wheel = st.stitched_review.unwrap().scroll_y;
        assert!(y_after_wheel > 0);

        let kdown = st.on_key_down(OverlayKey::Down, OverlayModifiers::default());
        assert!(kdown.needs_invalidate());
        assert!(st.stitched_review.unwrap().scroll_y > y_after_wheel);

        let pgdn = st.on_key_down(OverlayKey::PageDown, OverlayModifiers::default());
        assert!(pgdn.needs_invalidate());
        let _ = st.on_key_down(OverlayKey::End, OverlayModifiers::default());
        assert_eq!(
            st.stitched_review.unwrap().scroll_y,
            st.stitched_review.unwrap().max_scroll_y()
        );
        let _ = st.on_key_down(OverlayKey::Home, OverlayModifiers::default());
        assert_eq!(st.stitched_review.unwrap().scroll_y, 0);
        let _ = st.on_key_down(OverlayKey::PageDown, OverlayModifiers::default());
        let y_before_pgup = st.stitched_review.unwrap().scroll_y;
        let _ = st.on_key_down(OverlayKey::PageUp, OverlayModifiers::default());
        assert!(st.stitched_review.unwrap().scroll_y < y_before_pgup);

        // Drag-panning in Select tool
        let pan_down = st.on_lbutton_down(0, vp.x + 100, vp.y + 200, false);
        assert!(pan_down.set_capture);
        assert!(matches!(st.drag, DragMode::PanningStitched { .. }));
        let pan_move = st.on_mouse_move(0, vp.x + 100, vp.y + 80, false, None);
        assert!(pan_move.needs_invalidate());
        assert_eq!(st.stitched_review.unwrap().scroll_y, 120);
        let pan_up = st.on_lbutton_up(false);
        assert!(pan_up.release_capture);

        // Drawing an annotation while scrolled stores coordinates in stitched image space
        st.tool = ScreenshotTool::Rect;
        st.on_lbutton_down(0, vp.x + 50, vp.y + 40, false);
        st.on_mouse_move(0, vp.x + 150, vp.y + 120, false, None);
        st.on_lbutton_up(false);
        let item = st.doc.items().last().expect("rect committed");
        assert!(matches!(
            item.kind,
            AnnotationKind::Rect { rect } if rect == RectI32::new(50, 160, 100, 80)
        ));
        let mapped_back = st.doc_to_virtual_point(PointF32::new(50.0, 160.0));
        assert_eq!(
            mapped_back,
            PointF32::new((vp.x + 50) as f32, (vp.y + 40) as f32)
        );

        // Undo & Redo work
        assert!(st.doc.can_undo());
        st.execute_toolbar_action(ToolbarAction::Undo, false);
        assert!(st.doc.items().is_empty());
        st.execute_toolbar_action(ToolbarAction::Redo, false);
        assert_eq!(st.doc.items().len(), 1);

        // ScrollCapture action and 'L' key are no-ops while already in stitched review
        assert!(
            st.execute_toolbar_action(ToolbarAction::ScrollCapture, false)
                .effect
                .is_none()
        );
        assert!(
            st.on_key_down(OverlayKey::Char(b'L'), OverlayModifiers::default())
                .effect
                .is_none()
        );

        // All editing / export / OCR / redact / pin / beautify / cancel actions work
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::PrivacyRedact, false)
                .effect,
            Some(OverlayEffect::RunPrivacyRedact)
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Ocr, false).effect,
            Some(OverlayEffect::RunOcrAndQr)
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Pin, false).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: true
            })
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Save, false).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: true,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::Done, false).effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: false,
                pin_mode: false
            })
        );
        assert_eq!(
            st.on_rbutton_up().effect,
            Some(OverlayEffect::CancelSession)
        );
        assert_eq!(
            st.on_key_down(OverlayKey::Escape, OverlayModifiers::default())
                .effect,
            Some(OverlayEffect::CancelSession)
        );
    }

    #[test]
    fn save_as_toolbar_shortcut_tooltip_and_orthogonal_export_flags() {
        let mut st = make_annotating_state(RectI32::new(100, 100, 320, 240));

        assert_eq!(
            st.execute_toolbar_action(ToolbarAction::SaveAs, false)
                .effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: true,
                pin_mode: false,
            })
        );
        assert_eq!(
            st.on_key_down(
                OverlayKey::Char(b'S'),
                OverlayModifiers {
                    ctrl: true,
                    shift: true,
                },
            )
            .effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: false,
                save_as: true,
                pin_mode: false,
            })
        );
        assert_eq!(
            st.on_key_down(
                OverlayKey::Char(b'S'),
                OverlayModifiers {
                    ctrl: true,
                    shift: false,
                },
            )
            .effect,
            Some(OverlayEffect::FinishCapture {
                save_to_disk: true,
                save_as: false,
                pin_mode: false,
            })
        );
        assert_eq!(
            toolbar_tooltip(ToolbarAction::SaveAs, UiLanguage::Zh),
            "另存为 (Ctrl+Shift+S)"
        );
        assert_eq!(
            toolbar_tooltip(ToolbarAction::SaveAs, UiLanguage::En),
            "Save As (Ctrl+Shift+S)"
        );

        // Interactive orthogonal copy/save matrix
        assert_eq!(
            resolve_interactive_export_flags(false, false, false, true, false),
            (true, false)
        );
        assert_eq!(
            resolve_interactive_export_flags(false, false, false, true, true),
            (true, true)
        );
        assert_eq!(
            resolve_interactive_export_flags(true, false, false, false, false),
            (false, true)
        );
        assert_eq!(
            resolve_interactive_export_flags(false, true, false, true, false),
            (true, true)
        );
        assert_eq!(
            resolve_interactive_export_flags(false, true, false, false, false),
            (false, true)
        );
        assert_eq!(
            resolve_interactive_export_flags(true, true, true, true, true),
            (true, false)
        );
        assert_eq!(
            resolve_interactive_export_flags(false, false, true, false, true),
            (false, false)
        );

        // Direct (overlay-less) orthogonal copy/save matrix
        assert_eq!(resolve_direct_export_flags(true, false), (true, false));
        assert_eq!(resolve_direct_export_flags(true, true), (true, true));
        assert_eq!(resolve_direct_export_flags(false, true), (false, true));
        assert_eq!(resolve_direct_export_flags(false, false), (false, true));
    }

    #[test]
    fn copy_only_mode_writes_png_once_and_never_writes_last_screenshot_cache() {
        let dir = std::env::temp_dir().join(format!(
            "dland_copy_only_single_write_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let gallery_target = dir.join("DLAND_shot_1700000000000.png");
        let last_cache = crate::export::last_screenshot_cache_path();
        let fake_png = b"\x89PNG\r\n\x1a\nFAKE_PNG_BYTES".to_vec();

        let mut encode_calls = 0usize;
        let mut copy_calls = 0usize;
        let mut disk_write_paths: Vec<PathBuf> = Vec::new();

        let outcome = export_captured_image_with(
            ScreenshotFormat::Png,
            false, // save_requested = false (copy-only mode)
            true,  // copy_requested = true
            |fmt| {
                encode_calls += 1;
                assert_eq!(fmt, ScreenshotFormat::Png);
                Ok((fake_png.clone(), ScreenshotFormat::Png))
            },
            |png| {
                copy_calls += 1;
                assert_eq!(png, fake_png.as_slice());
                Ok(())
            },
            |_fmt, _bytes| {
                panic!("save_fn must not be called in copy-only mode");
            },
            |png| {
                crate::export::write_file_atomic(&gallery_target, png)?;
                disk_write_paths.push(gallery_target.clone());
                Ok(gallery_target.clone())
            },
        );

        assert_eq!(encode_calls, 1, "PNG must be encoded strictly once");
        assert_eq!(copy_calls, 1, "clipboard copy must run once");
        assert_eq!(
            disk_write_paths.len(),
            1,
            "copy-only mode must perform strictly 1 atomic disk write"
        );
        assert_eq!(disk_write_paths[0], gallery_target);
        assert_ne!(
            disk_write_paths[0], last_cache,
            "copy-only mode must not write DLAND_last_screenshot.png"
        );
        assert!(outcome.copied_to_clipboard);
        assert!(outcome.saved_path.is_none());
        assert_eq!(outcome.drag_file_path.as_ref(), Some(&gallery_target));
        assert_eq!(std::fs::read(&gallery_target).unwrap(), fake_png);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn jpeg_save_with_auto_copy_writes_saved_file_once_without_gallery_fallback_write() {
        let mut encoded_formats = Vec::new();
        let mut copied_bytes = Vec::new();
        let mut saved_calls = 0usize;
        let mut fallback_calls = 0usize;

        let outcome = export_captured_image_with(
            ScreenshotFormat::Jpeg,
            true,
            true,
            |fmt| {
                encoded_formats.push(fmt);
                match fmt {
                    ScreenshotFormat::Png => Ok((b"PNG_DATA".to_vec(), ScreenshotFormat::Png)),
                    ScreenshotFormat::Jpeg => Ok((b"JPG_DATA".to_vec(), ScreenshotFormat::Jpeg)),
                    ScreenshotFormat::WebP => Ok((b"WEBP_DATA".to_vec(), ScreenshotFormat::WebP)),
                }
            },
            |png| {
                copied_bytes = png.to_vec();
                Ok(())
            },
            |actual_fmt, bytes| {
                saved_calls += 1;
                assert_eq!(actual_fmt, ScreenshotFormat::Jpeg);
                assert_eq!(bytes, b"JPG_DATA");
                Ok(PathBuf::from("/tmp/shot.jpg"))
            },
            |_png| {
                fallback_calls += 1;
                Ok(PathBuf::from("/tmp/fallback.png"))
            },
        );

        assert_eq!(
            encoded_formats,
            vec![ScreenshotFormat::Png, ScreenshotFormat::Jpeg]
        );
        assert_eq!(copied_bytes, b"PNG_DATA");
        assert_eq!(saved_calls, 1);
        assert_eq!(
            fallback_calls, 0,
            "successful explicit save must not trigger gallery fallback write"
        );
        assert!(outcome.copied_to_clipboard);
        assert!(!outcome.save_failed);
        assert_eq!(outcome.saved_path, Some(PathBuf::from("/tmp/shot.jpg")));
    }

    #[test]
    fn invalidation_scope_merge_and_target_resolution_cover_all_combinations() {
        let collect_targets = |scope: InvalidationScope, active: usize, count: usize| {
            let mut out = Vec::new();
            scope.for_each_target(active, count, |idx| out.push(idx));
            out
        };

        // Identity (None) and absorbing (All) laws
        for s in [
            InvalidationScope::None,
            InvalidationScope::ActiveOnly,
            InvalidationScope::Monitors(0, 1),
            InvalidationScope::All,
        ] {
            assert_eq!(InvalidationScope::None.merge(s), s);
            assert_eq!(s.merge(InvalidationScope::None), s);
            assert_eq!(InvalidationScope::All.merge(s), InvalidationScope::All);
            assert_eq!(s.merge(InvalidationScope::All), InvalidationScope::All);
        }

        assert!(!InvalidationScope::None.needs_invalidation());
        assert!(InvalidationScope::ActiveOnly.needs_invalidation());
        assert!(InvalidationScope::Monitors(0, 1).needs_invalidation());
        assert!(InvalidationScope::All.needs_invalidation());

        // ActiveOnly + ActiveOnly stays ActiveOnly
        assert_eq!(
            InvalidationScope::ActiveOnly.merge(InvalidationScope::ActiveOnly),
            InvalidationScope::ActiveOnly
        );

        // ActiveOnly + Monitors(a, b) upgrades to All so an unknown active_monitor is never lost
        assert_eq!(
            InvalidationScope::ActiveOnly.merge(InvalidationScope::Monitors(0, 1)),
            InvalidationScope::All
        );
        assert_eq!(
            InvalidationScope::Monitors(0, 1).merge(InvalidationScope::ActiveOnly),
            InvalidationScope::All
        );

        // Monitors + Monitors merges cleanly up to 2 unique indices and upgrades to All at 3+
        assert_eq!(
            InvalidationScope::Monitors(0, 1).merge(InvalidationScope::Monitors(1, 0)),
            InvalidationScope::Monitors(0, 1)
        );
        assert_eq!(
            InvalidationScope::Monitors(0, 0).merge(InvalidationScope::Monitors(1, 1)),
            InvalidationScope::Monitors(0, 1)
        );
        assert_eq!(
            InvalidationScope::Monitors(2, 2).merge(InvalidationScope::Monitors(2, 2)),
            InvalidationScope::Monitors(2, 2)
        );
        assert_eq!(
            InvalidationScope::Monitors(0, 1).merge(InvalidationScope::Monitors(1, 2)),
            InvalidationScope::All
        );

        // Target resolution: deduplication and bounds safety
        assert_eq!(
            collect_targets(InvalidationScope::None, 1, 3),
            Vec::<usize>::new()
        );
        assert_eq!(
            collect_targets(InvalidationScope::ActiveOnly, 1, 3),
            vec![1]
        );
        assert_eq!(
            collect_targets(InvalidationScope::ActiveOnly, 5, 3),
            Vec::<usize>::new()
        );
        assert_eq!(
            collect_targets(InvalidationScope::Monitors(0, 1), 1, 3),
            vec![0, 1]
        );
        assert_eq!(
            collect_targets(InvalidationScope::Monitors(1, 1), 1, 3),
            vec![1]
        );
        assert_eq!(
            collect_targets(InvalidationScope::Monitors(0, 9), 0, 3),
            vec![0]
        );
        assert_eq!(collect_targets(InvalidationScope::All, 0, 3), vec![0, 1, 2]);
    }

    #[test]
    fn multimonitor_same_screen_interactions_emit_active_only_invalidation() {
        let monitors = vec![
            RectI32::new(0, 0, 1920, 1080),
            RectI32::new(1920, 0, 1920, 1080),
            RectI32::new(3840, 0, 1920, 1080),
        ];
        let mut st = OverlayInteractionState::new(
            monitors,
            1,
            (2100, 200),
            ScreenshotConfig::default(),
            UiLanguage::En,
        );

        let assert_active_only = |cmd: &OverlayCommand, active: usize| {
            assert_eq!(cmd.invalidation, InvalidationScope::ActiveOnly);
            let mut targets = Vec::new();
            cmd.invalidation
                .for_each_target(active, 3, |idx| targets.push(idx));
            assert_eq!(targets, vec![active]);
        };

        // Selecting idle move on the same monitor
        let mv = st.on_mouse_move(1, 2200, 260, false, Some(RectI32::new(2000, 100, 600, 400)));
        assert_active_only(&mv, 1);

        // Tab cycles color format on active monitor only
        let tab = st.on_key_down(OverlayKey::Tab, OverlayModifiers::default());
        assert_active_only(&tab, 1);

        // Selecting drag & release on monitor 1
        let down = st.on_lbutton_down(1, 2100, 150, false);
        assert_active_only(&down, 1);
        let drag = st.on_mouse_move(1, 2600, 550, false, None);
        assert_active_only(&drag, 1);
        let up = st.on_lbutton_up(false);
        assert_active_only(&up, 1);
        assert_eq!(st.state, ScreenshotSessionState::Annotating);

        // Toolbar tool selection, drawing, undo/redo, beautify, toast timer
        let tool_cmd = st.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Rect), false);
        assert_active_only(&tool_cmd, 1);
        let d_down = st.on_lbutton_down(1, 2150, 200, false);
        assert_active_only(&d_down, 1);
        let d_move = st.on_mouse_move(1, 2350, 350, false, None);
        assert_active_only(&d_move, 1);
        let d_up = st.on_lbutton_up(false);
        assert_active_only(&d_up, 1);

        // Capture lost during active drag
        let _ = st.on_lbutton_down(1, 2160, 210, false);
        let lost = st.on_capture_lost();
        assert_active_only(&lost, 1);

        // Ctrl+Z / Ctrl+Y
        let ctrl = OverlayModifiers {
            ctrl: true,
            shift: false,
        };
        let undo = st.on_key_down(OverlayKey::Char(b'Z'), ctrl);
        assert_active_only(&undo, 1);
        let redo = st.on_key_down(OverlayKey::Char(b'Y'), ctrl);
        assert_active_only(&redo, 1);

        // Selection arrow nudge
        let nudge = st.on_key_down(OverlayKey::Right, OverlayModifiers::default());
        assert_active_only(&nudge, 1);

        // Inline text & IME input
        let txt_tool = st.execute_toolbar_action(ToolbarAction::Tool(ScreenshotTool::Text), false);
        assert_active_only(&txt_tool, 1);
        let txt_click = st.on_lbutton_down(1, 2200, 250, false);
        assert_active_only(&txt_click, 1);
        let ime_comp = st.on_ime_composition(None, Some("ni"));
        assert_active_only(&ime_comp, 1);
        let ime_end = st.on_ime_end();
        assert_active_only(&ime_end, 1);
        let ch = st.on_char('A' as u32, false);
        assert_active_only(&ch, 1);
        let esc = st.on_key_down(OverlayKey::Escape, OverlayModifiers::default());
        assert_active_only(&esc, 1);

        // Toast + toast timer
        let toast = st.set_toast("Saved");
        assert_active_only(&toast, 1);
        let timer = st.on_toast_timer();
        assert_active_only(&timer, 1);

        // Stitched review scroll wheel & page down
        let enter_sr =
            st.enter_stitched_review(RectI32::new(2100, 150, 500, 400), 500, 2400, 4, false);
        assert_active_only(&enter_sr, 1);
        let wheel = st.on_mouse_wheel(-120);
        assert_active_only(&wheel, 1);
        let pgdn = st.on_key_down(OverlayKey::PageDown, OverlayModifiers::default());
        assert_active_only(&pgdn, 1);

        // Right-click exits stitched review; clear stitched_review and test Annotating->Selecting right-click
        st.stitched_review = None;
        let rclick = st.on_rbutton_up();
        assert_active_only(&rclick, 1);
        assert_eq!(st.state, ScreenshotSessionState::Selecting);
    }

    #[test]
    fn multimonitor_cross_screen_selecting_invalidates_only_prev_and_next_monitors() {
        let monitors = vec![
            RectI32::new(0, 0, 1920, 1080),
            RectI32::new(1920, 0, 1920, 1080),
            RectI32::new(3840, 0, 1920, 1080),
        ];
        let mut st = OverlayInteractionState::new(
            monitors,
            0,
            (400, 400),
            ScreenshotConfig::default(),
            UiLanguage::En,
        );

        let collect_targets = |scope: InvalidationScope, active: usize| {
            let mut out = Vec::new();
            scope.for_each_target(active, 3, |idx| out.push(idx));
            out
        };

        // Cross-monitor idle hover: monitor 0 -> monitor 1 invalidates only (0, 1), never 2
        let cross_mv =
            st.on_mouse_move(1, 2100, 300, false, Some(RectI32::new(2000, 100, 400, 300)));
        assert_eq!(st.active_monitor, 1);
        assert_eq!(cross_mv.invalidation, InvalidationScope::Monitors(0, 1));
        assert_eq!(
            collect_targets(cross_mv.invalidation, st.active_monitor),
            vec![0, 1]
        );

        // Subsequent hover on monitor 1 invalidates only monitor 1
        let same_mv =
            st.on_mouse_move(1, 2150, 320, false, Some(RectI32::new(2000, 100, 400, 300)));
        assert_eq!(same_mv.invalidation, InvalidationScope::ActiveOnly);
        assert_eq!(
            collect_targets(same_mv.invalidation, st.active_monitor),
            vec![1]
        );

        // Cross-monitor LButtonDown in Selecting: monitor 1 -> monitor 2 invalidates only (1, 2), never 0
        let cross_down = st.on_lbutton_down(2, 4000, 200, false);
        assert_eq!(st.active_monitor, 2);
        assert!(cross_down.set_capture);
        assert_eq!(cross_down.invalidation, InvalidationScope::Monitors(1, 2));
        assert_eq!(
            collect_targets(cross_down.invalidation, st.active_monitor),
            vec![1, 2]
        );

        // Dragging and releasing selection on monitor 2 invalidates only monitor 2
        let drag = st.on_mouse_move(2, 4400, 500, false, None);
        assert_eq!(drag.invalidation, InvalidationScope::ActiveOnly);
        assert_eq!(
            collect_targets(drag.invalidation, st.active_monitor),
            vec![2]
        );
        let up = st.on_lbutton_up(false);
        assert_eq!(up.invalidation, InvalidationScope::ActiveOnly);
        assert_eq!(st.state, ScreenshotSessionState::Annotating);

        // Clicking an inactive monitor while Annotating does not invalidate any monitor
        let inactive_click = st.on_lbutton_down(0, 300, 300, false);
        assert_eq!(inactive_click.invalidation, InvalidationScope::None);
        assert!(!inactive_click.needs_invalidate());
    }
}
