//! Non-destructive vector annotation engine, selection geometry, color palette,
//! curve smoothing, and unlimited Undo/Redo command stack for DLAND screenshots.

use serde::{Deserialize, Serialize};

/// 8-bit sRGBA color used across annotations, color picker, and theme tokens.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub struct Rgba {
    pub r: u8,
    pub g: u8,
    pub b: u8,
    pub a: u8,
}

impl Rgba {
    pub const fn rgb(r: u8, g: u8, b: u8) -> Self {
        Self { r, g, b, a: 255 }
    }

    #[allow(clippy::self_named_constructors)]
    pub const fn rgba(r: u8, g: u8, b: u8, a: u8) -> Self {
        Self { r, g, b, a }
    }

    /// Parses `#RRGGBB` or `#RRGGBBAA` (with or without leading `#`).
    pub fn from_hex(hex: &str) -> Option<Self> {
        let s = hex.trim().strip_prefix('#').unwrap_or(hex.trim());
        if !s.is_ascii() {
            return None;
        }
        match s.len() {
            6 => Some(Self {
                r: u8::from_str_radix(&s[0..2], 16).ok()?,
                g: u8::from_str_radix(&s[2..4], 16).ok()?,
                b: u8::from_str_radix(&s[4..6], 16).ok()?,
                a: 255,
            }),
            8 => Some(Self {
                r: u8::from_str_radix(&s[0..2], 16).ok()?,
                g: u8::from_str_radix(&s[2..4], 16).ok()?,
                b: u8::from_str_radix(&s[4..6], 16).ok()?,
                a: u8::from_str_radix(&s[6..8], 16).ok()?,
            }),
            _ => None,
        }
    }

    pub fn to_hex(&self) -> String {
        if self.a == 255 {
            format!("#{:02X}{:02X}{:02X}", self.r, self.g, self.b)
        } else {
            format!("#{:02X}{:02X}{:02X}{:02X}", self.r, self.g, self.b, self.a)
        }
    }

    pub fn to_rgb_string(&self) -> String {
        format!("rgb({}, {}, {})", self.r, self.g, self.b)
    }

    pub fn to_hsl_string(&self) -> String {
        let r = self.r as f32 / 255.0;
        let g = self.g as f32 / 255.0;
        let b = self.b as f32 / 255.0;
        let max = r.max(g).max(b);
        let min = r.min(g).min(b);
        let l = (max + min) * 0.5;
        let d = max - min;

        let (h, s) = if d.abs() < 1e-6 {
            (0.0, 0.0)
        } else {
            let s = if l > 0.5 {
                d / (2.0 - max - min)
            } else {
                d / (max + min)
            };
            let h = if (max - r).abs() < 1e-6 {
                ((g - b) / d + if g < b { 6.0 } else { 0.0 }) * 60.0
            } else if (max - g).abs() < 1e-6 {
                ((b - r) / d + 2.0) * 60.0
            } else {
                ((r - g) / d + 4.0) * 60.0
            };
            (h, s)
        };

        format!(
            "hsl({}, {}%, {}%)",
            h.round() as i32,
            (s * 100.0).round() as i32,
            (l * 100.0).round() as i32
        )
    }
}

/// Curated 8-color WeChat-inspired quick-pick palette.
pub const WECHAT_PALETTE: [Rgba; 8] = [
    Rgba::rgb(0xFA, 0x51, 0x51), // WeChat Red
    Rgba::rgb(0xFF, 0xC3, 0x00), // Amber Yellow
    Rgba::rgb(0x07, 0xC1, 0x60), // WeChat Green
    Rgba::rgb(0x10, 0xAE, 0xFF), // Sky Blue
    Rgba::rgb(0x7C, 0x5C, 0xFF), // Violet
    Rgba::rgb(0xFF, 0xFF, 0xFF), // White
    Rgba::rgb(0x1E, 0x1E, 0x1E), // Charcoal
    Rgba::rgb(0x8E, 0x8E, 0x93), // Neutral Gray
];

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct RectI32 {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

impl RectI32 {
    pub const fn new(x: i32, y: i32, width: i32, height: i32) -> Self {
        Self {
            x,
            y,
            width,
            height,
        }
    }

    pub fn from_corners(x0: i32, y0: i32, x1: i32, y1: i32) -> Self {
        let left = x0.min(x1);
        let top = y0.min(y1);
        Self {
            x: left,
            y: top,
            width: x0.abs_diff(x1) as i32,
            height: y0.abs_diff(y1) as i32,
        }
    }

    pub fn right(&self) -> i32 {
        self.x.saturating_add(self.width)
    }

    pub fn bottom(&self) -> i32 {
        self.y.saturating_add(self.height)
    }

    pub fn contains(&self, px: i32, py: i32) -> bool {
        px >= self.x && px < self.right() && py >= self.y && py < self.bottom()
    }

    pub fn clamp_within(&self, bounds: RectI32) -> Self {
        let w = self.width.clamp(0, bounds.width.max(0));
        let h = self.height.clamp(0, bounds.height.max(0));
        let max_x = bounds.right().saturating_sub(w);
        let max_y = bounds.bottom().saturating_sub(h);
        Self {
            x: self.x.clamp(bounds.x, max_x.max(bounds.x)),
            y: self.y.clamp(bounds.y, max_y.max(bounds.y)),
            width: w,
            height: h,
        }
    }

    pub fn inflate(&self, pad: i32) -> Self {
        Self {
            x: self.x.saturating_sub(pad),
            y: self.y.saturating_sub(pad),
            width: self.width.saturating_add(pad * 2).max(0),
            height: self.height.saturating_add(pad * 2).max(0),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct PointF32 {
    pub x: f32,
    pub y: f32,
}

impl PointF32 {
    pub const fn new(x: f32, y: f32) -> Self {
        Self { x, y }
    }

    pub fn distance_to(&self, other: Self) -> f32 {
        let dx = self.x - other.x;
        let dy = self.y - other.y;
        (dx * dx + dy * dy).sqrt()
    }

    pub fn translate(&self, dx: f32, dy: f32) -> Self {
        Self {
            x: self.x + dx,
            y: self.y + dy,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AspectLock {
    Free,
    Square1x1,
    Ratio16x9,
    Ratio4x3,
}

impl AspectLock {
    pub fn ratio(&self) -> Option<f64> {
        match self {
            AspectLock::Free => None,
            AspectLock::Square1x1 => Some(1.0),
            AspectLock::Ratio16x9 => Some(16.0 / 9.0),
            AspectLock::Ratio4x3 => Some(4.0 / 3.0),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ResizeHandle {
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left,
    Body,
}

/// Interactive physical-pixel selection rectangle with smart toolbar placement.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SelectionBox {
    pub rect: RectI32,
}

impl SelectionBox {
    pub fn from_drag(
        anchor: (i32, i32),
        current: (i32, i32),
        lock: AspectLock,
        bounds: RectI32,
    ) -> Self {
        let dx = current.0 - anchor.0;
        let dy = current.1 - anchor.1;
        let (adj_dx, adj_dy) = if let Some(r) = lock.ratio() {
            let aw = dx.abs() as f64;
            let ah = dy.abs() as f64;
            if aw / r >= ah {
                let target_h = (aw / r).round() as i32;
                (dx, if dy < 0 { -target_h } else { target_h })
            } else {
                let target_w = (ah * r).round() as i32;
                (if dx < 0 { -target_w } else { target_w }, dy)
            }
        } else {
            (dx, dy)
        };

        let end_x = (anchor.0 + adj_dx).clamp(bounds.x, bounds.right());
        let end_y = (anchor.1 + adj_dy).clamp(bounds.y, bounds.bottom());
        let start_x = anchor.0.clamp(bounds.x, bounds.right());
        let start_y = anchor.1.clamp(bounds.y, bounds.bottom());
        Self {
            rect: RectI32::from_corners(start_x, start_y, end_x, end_y),
        }
    }

    pub fn nudge(&mut self, dx: i32, dy: i32, bounds: RectI32) {
        let moved = RectI32::new(
            self.rect.x.saturating_add(dx),
            self.rect.y.saturating_add(dy),
            self.rect.width,
            self.rect.height,
        );
        self.rect = moved.clamp_within(bounds);
    }

    pub fn resize_edge(
        &mut self,
        handle: ResizeHandle,
        dx: i32,
        dy: i32,
        lock: AspectLock,
        bounds: RectI32,
    ) {
        if handle == ResizeHandle::Body {
            self.nudge(dx, dy, bounds);
            return;
        }

        let mut l = self.rect.x;
        let mut t = self.rect.y;
        let mut r = self.rect.right();
        let mut b = self.rect.bottom();

        let anchor_left = !matches!(
            handle,
            ResizeHandle::Left | ResizeHandle::TopLeft | ResizeHandle::BottomLeft
        );
        let anchor_top = !matches!(
            handle,
            ResizeHandle::Top | ResizeHandle::TopLeft | ResizeHandle::TopRight
        );

        match handle {
            ResizeHandle::Body => return,
            ResizeHandle::Left => l = l.saturating_add(dx),
            ResizeHandle::Right => r = r.saturating_add(dx),
            ResizeHandle::Top => t = t.saturating_add(dy),
            ResizeHandle::Bottom => b = b.saturating_add(dy),
            ResizeHandle::TopLeft => {
                l = l.saturating_add(dx);
                t = t.saturating_add(dy);
            }
            ResizeHandle::TopRight => {
                r = r.saturating_add(dx);
                t = t.saturating_add(dy);
            }
            ResizeHandle::BottomRight => {
                r = r.saturating_add(dx);
                b = b.saturating_add(dy);
            }
            ResizeHandle::BottomLeft => {
                l = l.saturating_add(dx);
                b = b.saturating_add(dy);
            }
        }

        let min_size = 1;
        if let Some(ratio) = lock.ratio() {
            let max_w = if anchor_left {
                bounds.right().saturating_sub(l)
            } else {
                r.saturating_sub(bounds.x)
            }
            .max(min_size);
            let max_h = if anchor_top {
                bounds.bottom().saturating_sub(t)
            } else {
                b.saturating_sub(bounds.y)
            }
            .max(min_size);

            let raw_w = (r.saturating_sub(l)).max(min_size);
            let raw_h = (b.saturating_sub(t)).max(min_size);

            let (mut w, mut h) = match handle {
                ResizeHandle::Left | ResizeHandle::Right => {
                    let w = raw_w.clamp(min_size, max_w);
                    let h = ((w as f64) / ratio).round().max(1.0) as i32;
                    (w, h)
                }
                ResizeHandle::Top | ResizeHandle::Bottom => {
                    let h = raw_h.clamp(min_size, max_h);
                    let w = ((h as f64) * ratio).round().max(1.0) as i32;
                    (w, h)
                }
                _ => {
                    let w = raw_w.clamp(min_size, max_w);
                    let h_from_w = ((w as f64) / ratio).round().max(1.0) as i32;
                    if h_from_w <= raw_h.clamp(min_size, max_h) {
                        (w, h_from_w)
                    } else {
                        let h = raw_h.clamp(min_size, max_h);
                        let w_from_h = ((h as f64) * ratio).round().max(1.0) as i32;
                        (w_from_h, h)
                    }
                }
            };

            if h > max_h {
                h = max_h;
                w = ((h as f64) * ratio).round().max(1.0) as i32;
            }
            if w > max_w {
                w = max_w;
                h = ((w as f64) / ratio).round().max(1.0) as i32;
            }
            w = w.clamp(min_size, max_w);
            h = h.clamp(min_size, max_h);

            let (nl, nr) = if anchor_left {
                (l, l.saturating_add(w))
            } else {
                (r.saturating_sub(w), r)
            };
            let (nt, nb) = if anchor_top {
                (t, t.saturating_add(h))
            } else {
                (b.saturating_sub(h), b)
            };
            self.rect = RectI32::from_corners(
                nl.clamp(bounds.x, bounds.right()),
                nt.clamp(bounds.y, bounds.bottom()),
                nr.clamp(bounds.x, bounds.right()),
                nb.clamp(bounds.y, bounds.bottom()),
            );
            return;
        }

        if r - l < min_size {
            if !anchor_left {
                l = r - min_size;
            } else {
                r = l + min_size;
            }
        }
        if b - t < min_size {
            if !anchor_top {
                t = b - min_size;
            } else {
                b = t + min_size;
            }
        }

        self.rect = RectI32::from_corners(
            l.clamp(bounds.x, bounds.right()),
            t.clamp(bounds.y, bounds.bottom()),
            r.clamp(bounds.x, bounds.right()),
            b.clamp(bounds.y, bounds.bottom()),
        );
    }

    pub fn hit_test_handle(&self, px: i32, py: i32, radius: i32) -> Option<ResizeHandle> {
        let l = self.rect.x;
        let t = self.rect.y;
        let r = self.rect.right();
        let b = self.rect.bottom();
        let mx = l + self.rect.width / 2;
        let my = t + self.rect.height / 2;

        let corners = [
            (l, t, ResizeHandle::TopLeft),
            (mx, t, ResizeHandle::Top),
            (r, t, ResizeHandle::TopRight),
            (r, my, ResizeHandle::Right),
            (r, b, ResizeHandle::BottomRight),
            (mx, b, ResizeHandle::Bottom),
            (l, b, ResizeHandle::BottomLeft),
            (l, my, ResizeHandle::Left),
        ];

        for (hx, hy, handle) in corners {
            if (px - hx).abs() <= radius && (py - hy).abs() <= radius {
                return Some(handle);
            }
        }

        if self.rect.contains(px, py) {
            Some(ResizeHandle::Body)
        } else {
            None
        }
    }

    /// Places the floating annotation toolbar:
    /// 1. Below the selection (right-aligned) when space permits.
    /// 2. Above the selection when near the bottom edge.
    /// 3. Inside the bottom edge of the selection when full-screen.
    pub fn place_toolbar(
        &self,
        toolbar_w: i32,
        toolbar_h: i32,
        margin: i32,
        monitor: RectI32,
    ) -> RectI32 {
        let desired_x = self.rect.right().saturating_sub(toolbar_w);
        let max_x = monitor.right().saturating_sub(toolbar_w + margin);
        let x = desired_x.clamp(monitor.x + margin, max_x.max(monitor.x + margin));

        let below_y = self.rect.bottom().saturating_add(margin);
        let above_y = self.rect.y.saturating_sub(toolbar_h + margin);

        let y = if below_y + toolbar_h + margin <= monitor.bottom() {
            below_y
        } else if above_y >= monitor.y + margin {
            above_y
        } else {
            self.rect.bottom().saturating_sub(toolbar_h + margin).clamp(
                monitor.y + margin,
                monitor
                    .bottom()
                    .saturating_sub(toolbar_h + margin)
                    .max(monitor.y + margin),
            )
        };

        RectI32::new(x, y, toolbar_w, toolbar_h)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ArrowStyle {
    WeChatTapered,
    Classic,
    Double,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum MosaicMode {
    Pixelate,
    GaussianBlur,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum MosaicShape {
    Brush(Vec<PointF32>),
    Rect(RectI32),
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AnnotationStyle {
    pub color: Rgba,
    pub stroke_width: f32,
    pub dashed: bool,
    pub filled: bool,
    pub corner_radius: f32,
    pub font_size: f32,
    pub bold: bool,
    pub text_bg_pill: bool,
}

impl Default for AnnotationStyle {
    fn default() -> Self {
        Self {
            color: WECHAT_PALETTE[0],
            stroke_width: 3.0,
            dashed: false,
            filled: false,
            corner_radius: 0.0,
            font_size: 18.0,
            bold: false,
            text_bg_pill: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum AnnotationKind {
    Rect {
        rect: RectI32,
    },
    Ellipse {
        rect: RectI32,
    },
    Arrow {
        start: PointF32,
        end: PointF32,
        style: ArrowStyle,
    },
    Line {
        start: PointF32,
        end: PointF32,
    },
    Freehand(Vec<PointF32>),
    Highlighter(Vec<PointF32>),
    Text {
        pos: PointF32,
        content: String,
    },
    Mosaic {
        mode: MosaicMode,
        shape: MosaicShape,
        intensity: f32,
    },
    StepBadge {
        center: PointF32,
        number: u32,
        tail: Option<PointF32>,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AnnotationHandle {
    TopLeft,
    TopRight,
    BottomRight,
    BottomLeft,
    Start,
    End,
    StepTail,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Annotation {
    pub id: u64,
    pub kind: AnnotationKind,
    pub style: AnnotationStyle,
}

impl Annotation {
    pub fn bounding_box(&self) -> RectI32 {
        match &self.kind {
            AnnotationKind::Rect { rect } | AnnotationKind::Ellipse { rect } => *rect,
            AnnotationKind::Arrow { start, end, .. } | AnnotationKind::Line { start, end } => {
                RectI32::from_corners(
                    start.x.round() as i32,
                    start.y.round() as i32,
                    end.x.round() as i32,
                    end.y.round() as i32,
                )
            }
            AnnotationKind::Freehand(pts)
            | AnnotationKind::Highlighter(pts)
            | AnnotationKind::Mosaic {
                shape: MosaicShape::Brush(pts),
                ..
            } => points_bounds(pts),
            AnnotationKind::Mosaic {
                shape: MosaicShape::Rect(rect),
                ..
            } => *rect,
            AnnotationKind::Text { pos, content } => {
                let mut line_count = 0usize;
                let mut max_chars = 1usize;
                for line in content.split('\n') {
                    line_count += 1;
                    max_chars = max_chars.max(line.chars().count());
                }
                let line_count = line_count.max(1);
                let est_w = (max_chars as f32 * self.style.font_size * 0.72).ceil() as i32;
                let est_h = (line_count as f32 * self.style.font_size * 1.35).ceil() as i32;
                RectI32::new(pos.x.round() as i32, pos.y.round() as i32, est_w, est_h)
            }
            AnnotationKind::StepBadge { center, tail, .. } => {
                let r = 13;
                let mut rect = RectI32::new(
                    center.x.round() as i32 - r,
                    center.y.round() as i32 - r,
                    r * 2,
                    r * 2,
                );
                if let Some(t) = tail {
                    let min_x = rect.x.min(t.x.round() as i32);
                    let min_y = rect.y.min(t.y.round() as i32);
                    let max_x = rect.right().max(t.x.round() as i32);
                    let max_y = rect.bottom().max(t.y.round() as i32);
                    rect = RectI32::from_corners(min_x, min_y, max_x, max_y);
                }
                rect
            }
        }
    }

    pub fn translate(&mut self, dx: f32, dy: f32) {
        let dxi = dx.round() as i32;
        let dyi = dy.round() as i32;
        match &mut self.kind {
            AnnotationKind::Rect { rect }
            | AnnotationKind::Ellipse { rect }
            | AnnotationKind::Mosaic {
                shape: MosaicShape::Rect(rect),
                ..
            } => {
                rect.x = rect.x.saturating_add(dxi);
                rect.y = rect.y.saturating_add(dyi);
            }
            AnnotationKind::Arrow { start, end, .. } | AnnotationKind::Line { start, end } => {
                *start = start.translate(dx, dy);
                *end = end.translate(dx, dy);
            }
            AnnotationKind::Freehand(pts)
            | AnnotationKind::Highlighter(pts)
            | AnnotationKind::Mosaic {
                shape: MosaicShape::Brush(pts),
                ..
            } => {
                for p in pts {
                    *p = p.translate(dx, dy);
                }
            }
            AnnotationKind::Text { pos, .. } => {
                *pos = pos.translate(dx, dy);
            }
            AnnotationKind::StepBadge { center, tail, .. } => {
                *center = center.translate(dx, dy);
                if let Some(t) = tail {
                    *t = t.translate(dx, dy);
                }
            }
        }
    }

    pub fn hit_test(&self, pt: PointF32, tolerance: f32) -> bool {
        let tol = tolerance.max(self.style.stroke_width * 0.75 + 4.0);
        match &self.kind {
            AnnotationKind::Line { start, end } | AnnotationKind::Arrow { start, end, .. } => {
                point_to_segment_dist(pt, *start, *end) <= tol
            }
            AnnotationKind::Freehand(pts)
            | AnnotationKind::Highlighter(pts)
            | AnnotationKind::Mosaic {
                shape: MosaicShape::Brush(pts),
                ..
            } => {
                if pts.len() == 1 {
                    return pt.distance_to(pts[0]) <= tol;
                }
                pts.windows(2)
                    .any(|w| point_to_segment_dist(pt, w[0], w[1]) <= tol)
            }
            AnnotationKind::Rect { rect } => {
                let pad = tol.ceil() as i32;
                let px = pt.x.round() as i32;
                let py = pt.y.round() as i32;
                if !rect.inflate(pad).contains(px, py) {
                    return false;
                }
                if self.style.filled {
                    return true;
                }
                let inner = rect.inflate(-pad);
                if inner.width <= 0 || inner.height <= 0 {
                    true
                } else {
                    !inner.contains(px, py)
                }
            }
            AnnotationKind::Ellipse { rect } => {
                let rx = rect.width as f32 * 0.5;
                let ry = rect.height as f32 * 0.5;
                if rx <= 0.0 || ry <= 0.0 {
                    return rect
                        .inflate(tol.ceil() as i32)
                        .contains(pt.x.round() as i32, pt.y.round() as i32);
                }
                let cx = rect.x as f32 + rx;
                let cy = rect.y as f32 + ry;
                let dx = pt.x - cx;
                let dy = pt.y - cy;
                let outer_rx = rx + tol;
                let outer_ry = ry + tol;
                let outer_val =
                    (dx * dx) / (outer_rx * outer_rx) + (dy * dy) / (outer_ry * outer_ry);
                if outer_val > 1.0 {
                    return false;
                }
                if self.style.filled {
                    return true;
                }
                let inner_rx = rx - tol;
                let inner_ry = ry - tol;
                if inner_rx <= 0.0 || inner_ry <= 0.0 {
                    true
                } else {
                    let inner_val =
                        (dx * dx) / (inner_rx * inner_rx) + (dy * dy) / (inner_ry * inner_ry);
                    inner_val >= 1.0
                }
            }
            _ => self
                .bounding_box()
                .inflate(tol.ceil() as i32)
                .contains(pt.x.round() as i32, pt.y.round() as i32),
        }
    }

    /// Returns interactive resize/endpoint handles for this annotation.
    /// Corner handles are exposed for `Rect`, `Ellipse`, and rectangular `Mosaic`;
    /// endpoint handles are exposed for `Line`, `Arrow`, and `StepBadge` tails.
    pub fn handles(&self) -> Vec<(AnnotationHandle, PointF32)> {
        match &self.kind {
            AnnotationKind::Rect { rect }
            | AnnotationKind::Ellipse { rect }
            | AnnotationKind::Mosaic {
                shape: MosaicShape::Rect(rect),
                ..
            } => vec![
                (
                    AnnotationHandle::TopLeft,
                    PointF32::new(rect.x as f32, rect.y as f32),
                ),
                (
                    AnnotationHandle::TopRight,
                    PointF32::new(rect.right() as f32, rect.y as f32),
                ),
                (
                    AnnotationHandle::BottomRight,
                    PointF32::new(rect.right() as f32, rect.bottom() as f32),
                ),
                (
                    AnnotationHandle::BottomLeft,
                    PointF32::new(rect.x as f32, rect.bottom() as f32),
                ),
            ],
            AnnotationKind::Line { start, end } | AnnotationKind::Arrow { start, end, .. } => {
                vec![
                    (AnnotationHandle::Start, *start),
                    (AnnotationHandle::End, *end),
                ]
            }
            AnnotationKind::StepBadge {
                tail: Some(tail), ..
            } => vec![(AnnotationHandle::StepTail, *tail)],
            _ => Vec::new(),
        }
    }

    /// Hit-tests interactive handles within `radius` pixels around each handle center.
    pub fn hit_test_handle(&self, pt: PointF32, radius: f32) -> Option<AnnotationHandle> {
        let r = radius.max(1.0);
        self.handles().into_iter().find_map(|(handle, pos)| {
            if (pt.x - pos.x).abs() <= r && (pt.y - pos.y).abs() <= r {
                Some(handle)
            } else {
                None
            }
        })
    }

    /// Returns the opposite/fixed anchor point used when dragging `handle`.
    pub fn handle_anchor(&self, handle: AnnotationHandle) -> Option<PointF32> {
        match (&self.kind, handle) {
            (
                AnnotationKind::Rect { rect }
                | AnnotationKind::Ellipse { rect }
                | AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(rect),
                    ..
                },
                AnnotationHandle::TopLeft,
            ) => Some(PointF32::new(rect.right() as f32, rect.bottom() as f32)),
            (
                AnnotationKind::Rect { rect }
                | AnnotationKind::Ellipse { rect }
                | AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(rect),
                    ..
                },
                AnnotationHandle::TopRight,
            ) => Some(PointF32::new(rect.x as f32, rect.bottom() as f32)),
            (
                AnnotationKind::Rect { rect }
                | AnnotationKind::Ellipse { rect }
                | AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(rect),
                    ..
                },
                AnnotationHandle::BottomRight,
            ) => Some(PointF32::new(rect.x as f32, rect.y as f32)),
            (
                AnnotationKind::Rect { rect }
                | AnnotationKind::Ellipse { rect }
                | AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(rect),
                    ..
                },
                AnnotationHandle::BottomLeft,
            ) => Some(PointF32::new(rect.right() as f32, rect.y as f32)),
            (
                AnnotationKind::Line { end, .. } | AnnotationKind::Arrow { end, .. },
                AnnotationHandle::Start,
            ) => Some(*end),
            (
                AnnotationKind::Line { start, .. } | AnnotationKind::Arrow { start, .. },
                AnnotationHandle::End,
            ) => Some(*start),
            (
                AnnotationKind::StepBadge {
                    center,
                    tail: Some(_),
                    ..
                },
                AnnotationHandle::StepTail,
            ) => Some(*center),
            _ => None,
        }
    }

    /// Applies an interactive handle drag from `anchor` toward `target`.
    /// Returns `true` if the annotation geometry changed.
    pub fn apply_handle_drag(
        &mut self,
        handle: AnnotationHandle,
        anchor: PointF32,
        target: PointF32,
        shift: bool,
    ) -> bool {
        match (&mut self.kind, handle) {
            (
                AnnotationKind::Rect { rect }
                | AnnotationKind::Ellipse { rect }
                | AnnotationKind::Mosaic {
                    shape: MosaicShape::Rect(rect),
                    ..
                },
                AnnotationHandle::TopLeft
                | AnnotationHandle::TopRight
                | AnnotationHandle::BottomRight
                | AnnotationHandle::BottomLeft,
            ) => {
                let mut dx = target.x - anchor.x;
                let mut dy = target.y - anchor.y;
                if shift {
                    let side = dx.abs().max(dy.abs());
                    dx = if dx < 0.0 { -side } else { side };
                    dy = if dy < 0.0 { -side } else { side };
                }
                const MIN_SIDE: f32 = 4.0;
                if dx.abs() < MIN_SIDE {
                    dx = if dx < 0.0 { -MIN_SIDE } else { MIN_SIDE };
                }
                if dy.abs() < MIN_SIDE {
                    dy = if dy < 0.0 { -MIN_SIDE } else { MIN_SIDE };
                }
                let next_rect = RectI32::from_corners(
                    anchor.x.round() as i32,
                    anchor.y.round() as i32,
                    (anchor.x + dx).round() as i32,
                    (anchor.y + dy).round() as i32,
                );
                if *rect == next_rect {
                    return false;
                }
                *rect = next_rect;
                true
            }
            (
                AnnotationKind::Line { start, .. } | AnnotationKind::Arrow { start, .. },
                AnnotationHandle::Start,
            ) => {
                let next = if shift {
                    snap_angle_15deg(anchor, target)
                } else {
                    target
                };
                if *start == next {
                    return false;
                }
                *start = next;
                true
            }
            (
                AnnotationKind::Line { end, .. } | AnnotationKind::Arrow { end, .. },
                AnnotationHandle::End,
            ) => {
                let next = if shift {
                    snap_angle_15deg(anchor, target)
                } else {
                    target
                };
                if *end == next {
                    return false;
                }
                *end = next;
                true
            }
            (AnnotationKind::StepBadge { tail, .. }, AnnotationHandle::StepTail) => {
                if *tail == Some(target) {
                    return false;
                }
                *tail = Some(target);
                true
            }
            _ => false,
        }
    }
}

fn points_bounds(pts: &[PointF32]) -> RectI32 {
    if pts.is_empty() {
        return RectI32::new(0, 0, 0, 0);
    }
    let mut min_x = f32::MAX;
    let mut min_y = f32::MAX;
    let mut max_x = f32::MIN;
    let mut max_y = f32::MIN;
    for p in pts {
        min_x = min_x.min(p.x);
        min_y = min_y.min(p.y);
        max_x = max_x.max(p.x);
        max_y = max_y.max(p.y);
    }
    RectI32::from_corners(
        min_x.floor() as i32,
        min_y.floor() as i32,
        max_x.ceil() as i32,
        max_y.ceil() as i32,
    )
}

fn point_to_segment_dist(p: PointF32, a: PointF32, b: PointF32) -> f32 {
    let abx = b.x - a.x;
    let aby = b.y - a.y;
    let len_sq = abx * abx + aby * aby;
    if len_sq <= 1e-6 {
        return p.distance_to(a);
    }
    let t = (((p.x - a.x) * abx + (p.y - a.y) * aby) / len_sq).clamp(0.0, 1.0);
    let proj = PointF32::new(a.x + abx * t, a.y + aby * t);
    p.distance_to(proj)
}

/// Snaps `end` around `start` to the nearest 15° angle increment (used when holding `Shift`).
pub fn snap_angle_15deg(start: PointF32, end: PointF32) -> PointF32 {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 1e-4 {
        return end;
    }
    let step = std::f32::consts::PI / 12.0; // 15°
    let angle = (dy.atan2(dx) / step).round() * step;
    PointF32::new(start.x + len * angle.cos(), start.y + len * angle.sin())
}

/// Simplifies a raw pointer stroke via Ramer–Douglas–Peucker and smooths interior
/// corners with midpoint quadratic Bezier sampling so mouse ink feels fluid.
pub fn smooth_polyline(points: &[PointF32], epsilon: f32) -> Vec<PointF32> {
    if points.len() <= 2 {
        return points.to_vec();
    }
    let simplified = rdp_simplify(points, epsilon.max(0.25));
    if simplified.len() <= 2 {
        return simplified;
    }

    let mut out = Vec::with_capacity(simplified.len() * 3);
    out.push(simplified[0]);
    for i in 1..simplified.len() - 1 {
        let p0 = mid_point(simplified[i - 1], simplified[i]);
        let p1 = simplified[i];
        let p2 = mid_point(simplified[i], simplified[i + 1]);
        for s in 1..=3 {
            let t = s as f32 / 3.0;
            let inv = 1.0 - t;
            out.push(PointF32::new(
                inv * inv * p0.x + 2.0 * inv * t * p1.x + t * t * p2.x,
                inv * inv * p0.y + 2.0 * inv * t * p1.y + t * t * p2.y,
            ));
        }
    }
    out.push(*simplified.last().unwrap());
    out
}

fn mid_point(a: PointF32, b: PointF32) -> PointF32 {
    PointF32::new((a.x + b.x) * 0.5, (a.y + b.y) * 0.5)
}

fn rdp_simplify(points: &[PointF32], epsilon: f32) -> Vec<PointF32> {
    if points.len() <= 2 {
        return points.to_vec();
    }
    let first = points[0];
    let last = *points.last().unwrap();
    let mut max_dist = 0.0f32;
    let mut max_idx = 0usize;
    for (i, &p) in points.iter().enumerate().take(points.len() - 1).skip(1) {
        let d = point_to_segment_dist(p, first, last);
        if d > max_dist {
            max_dist = d;
            max_idx = i;
        }
    }
    if max_dist > epsilon {
        let mut left = rdp_simplify(&points[..=max_idx], epsilon);
        let right = rdp_simplify(&points[max_idx..], epsilon);
        left.pop();
        left.extend(right);
        left
    } else {
        vec![first, last]
    }
}

#[derive(Debug, Clone)]
pub enum UndoCommand {
    Add {
        index: usize,
        annotation: Annotation,
    },
    AddBatch {
        entries: Vec<(usize, Annotation)>,
    },
    Remove {
        index: usize,
        annotation: Annotation,
    },
    Modify {
        before: Annotation,
        after: Annotation,
    },
}

/// Non-destructive annotation document paired with an unlimited Undo/Redo stack.
#[derive(Debug, Clone)]
pub struct AnnotationDocument {
    items: Vec<Annotation>,
    selected_id: Option<u64>,
    next_id: u64,
    next_step_number: u32,
    undo_stack: Vec<UndoCommand>,
    redo_stack: Vec<UndoCommand>,
}

impl Default for AnnotationDocument {
    fn default() -> Self {
        Self::new()
    }
}

impl AnnotationDocument {
    pub fn new() -> Self {
        Self {
            items: Vec::new(),
            selected_id: None,
            next_id: 1,
            next_step_number: 1,
            undo_stack: Vec::new(),
            redo_stack: Vec::new(),
        }
    }

    pub fn items(&self) -> &[Annotation] {
        &self.items
    }

    pub fn selected_id(&self) -> Option<u64> {
        self.selected_id
    }

    pub fn set_selected(&mut self, id: Option<u64>) {
        self.selected_id = id.filter(|target| self.items.iter().any(|a| a.id == *target));
    }

    pub fn next_step_number(&self) -> u32 {
        self.next_step_number
    }

    pub fn can_undo(&self) -> bool {
        !self.undo_stack.is_empty()
    }

    pub fn can_redo(&self) -> bool {
        !self.redo_stack.is_empty()
    }

    pub fn add(&mut self, kind: AnnotationKind, style: AnnotationStyle) -> u64 {
        let id = self.next_id;
        self.next_id += 1;
        let annotation = Annotation { id, kind, style };
        let index = self.items.len();
        self.items.push(annotation.clone());
        self.undo_stack.push(UndoCommand::Add { index, annotation });
        self.redo_stack.clear();
        self.recompute_next_step_number();
        id
    }

    /// Adds multiple annotations as a single atomic Undo/Redo transaction (e.g. one-click privacy redact).
    pub fn add_batch(&mut self, batch: Vec<(AnnotationKind, AnnotationStyle)>) -> Vec<u64> {
        if batch.is_empty() {
            return Vec::new();
        }
        let mut ids = Vec::with_capacity(batch.len());
        let mut entries = Vec::with_capacity(batch.len());
        for (kind, style) in batch {
            let id = self.next_id;
            self.next_id += 1;
            let annotation = Annotation { id, kind, style };
            let index = self.items.len();
            self.items.push(annotation.clone());
            entries.push((index, annotation));
            ids.push(id);
        }
        self.undo_stack.push(UndoCommand::AddBatch { entries });
        self.redo_stack.clear();
        self.recompute_next_step_number();
        ids
    }

    /// Convenience helper creating an auto-numbered step badge (`① ② ③…`).
    pub fn add_step_badge(
        &mut self,
        center: PointF32,
        tail: Option<PointF32>,
        style: AnnotationStyle,
    ) -> u64 {
        let number = self.next_step_number;
        self.add(
            AnnotationKind::StepBadge {
                center,
                number,
                tail,
            },
            style,
        )
    }

    pub fn remove(&mut self, id: u64) -> bool {
        let Some(index) = self.items.iter().position(|a| a.id == id) else {
            return false;
        };
        let annotation = self.items.remove(index);
        if self.selected_id == Some(id) {
            self.selected_id = None;
        }
        self.undo_stack
            .push(UndoCommand::Remove { index, annotation });
        self.redo_stack.clear();
        self.recompute_next_step_number();
        true
    }

    pub fn hit_test_top(&self, pt: PointF32, tolerance: f32) -> Option<u64> {
        self.items
            .iter()
            .rev()
            .find(|a| a.hit_test(pt, tolerance))
            .map(|a| a.id)
    }

    pub fn get(&self, id: u64) -> Option<&Annotation> {
        self.items.iter().find(|a| a.id == id)
    }

    pub fn translate(&mut self, id: u64, dx: f32, dy: f32) -> bool {
        let Some(item) = self.items.iter_mut().find(|a| a.id == id) else {
            return false;
        };
        let before = item.clone();
        item.translate(dx, dy);
        let after = item.clone();
        self.undo_stack.push(UndoCommand::Modify { before, after });
        self.redo_stack.clear();
        true
    }

    /// Translates an item during an interactive pointer drag without pushing per-pixel Undo entries.
    pub fn translate_live(&mut self, id: u64, dx: f32, dy: f32) -> bool {
        let Some(item) = self.items.iter_mut().find(|a| a.id == id) else {
            return false;
        };
        item.translate(dx, dy);
        true
    }

    /// Resizes or retargets an item handle during an interactive pointer drag without pushing
    /// per-pixel Undo entries. Commit once on pointer release via [`Self::commit_modify`].
    pub fn resize_handle_live(
        &mut self,
        id: u64,
        handle: AnnotationHandle,
        anchor: PointF32,
        target: PointF32,
        shift: bool,
    ) -> bool {
        let Some(item) = self.items.iter_mut().find(|a| a.id == id) else {
            return false;
        };
        item.apply_handle_drag(handle, anchor, target, shift)
    }

    /// Commits a single `UndoCommand::Modify` after one or more `translate_live` or
    /// `resize_handle_live` calls.
    pub fn commit_modify(&mut self, before: Annotation) -> bool {
        let Some(after) = self.items.iter().find(|a| a.id == before.id).cloned() else {
            return false;
        };
        if before == after {
            return false;
        }
        self.undo_stack.push(UndoCommand::Modify { before, after });
        self.redo_stack.clear();
        true
    }

    pub fn recolor(&mut self, id: u64, color: Rgba) -> bool {
        let Some(item) = self.items.iter_mut().find(|a| a.id == id) else {
            return false;
        };
        if item.style.color == color {
            return false;
        }
        let before = item.clone();
        item.style.color = color;
        let after = item.clone();
        self.undo_stack.push(UndoCommand::Modify { before, after });
        self.redo_stack.clear();
        true
    }

    /// Updates an annotation's full [`AnnotationStyle`] with undo/redo tracking.
    /// Returns `false` if the annotation does not exist or the style is unchanged.
    pub fn update_style(&mut self, id: u64, style: AnnotationStyle) -> bool {
        let Some(item) = self.items.iter_mut().find(|a| a.id == id) else {
            return false;
        };
        if item.style == style {
            return false;
        }
        let before = item.clone();
        item.style = style;
        let after = item.clone();
        self.undo_stack.push(UndoCommand::Modify { before, after });
        self.redo_stack.clear();
        true
    }

    pub fn update_text(&mut self, id: u64, content: impl Into<String>) -> bool {
        let Some(item) = self.items.iter_mut().find(|a| a.id == id) else {
            return false;
        };
        let new_content = content.into();
        let before = item.clone();
        if let AnnotationKind::Text { content: c, .. } = &mut item.kind {
            if *c == new_content {
                return false;
            }
            *c = new_content;
        } else {
            return false;
        }
        let after = item.clone();
        self.undo_stack.push(UndoCommand::Modify { before, after });
        self.redo_stack.clear();
        true
    }

    pub fn undo(&mut self) -> bool {
        let Some(cmd) = self.undo_stack.pop() else {
            return false;
        };
        match &cmd {
            UndoCommand::Add { annotation, .. } => {
                if let Some(pos) = self.items.iter().position(|a| a.id == annotation.id) {
                    self.items.remove(pos);
                }
                if self.selected_id == Some(annotation.id) {
                    self.selected_id = None;
                }
            }
            UndoCommand::AddBatch { entries } => {
                for (_, annotation) in entries.iter().rev() {
                    if let Some(pos) = self.items.iter().position(|a| a.id == annotation.id) {
                        self.items.remove(pos);
                    }
                    if self.selected_id == Some(annotation.id) {
                        self.selected_id = None;
                    }
                }
            }
            UndoCommand::Remove { index, annotation } => {
                let idx = (*index).min(self.items.len());
                self.items.insert(idx, annotation.clone());
            }
            UndoCommand::Modify { before, .. } => {
                if let Some(slot) = self.items.iter_mut().find(|a| a.id == before.id) {
                    *slot = before.clone();
                }
            }
        }
        self.redo_stack.push(cmd);
        self.recompute_next_step_number();
        true
    }

    pub fn redo(&mut self) -> bool {
        let Some(cmd) = self.redo_stack.pop() else {
            return false;
        };
        match &cmd {
            UndoCommand::Add { index, annotation } => {
                let idx = (*index).min(self.items.len());
                self.items.insert(idx, annotation.clone());
            }
            UndoCommand::AddBatch { entries } => {
                for (index, annotation) in entries {
                    let idx = (*index).min(self.items.len());
                    self.items.insert(idx, annotation.clone());
                }
            }
            UndoCommand::Remove { annotation, .. } => {
                if let Some(pos) = self.items.iter().position(|a| a.id == annotation.id) {
                    self.items.remove(pos);
                }
                if self.selected_id == Some(annotation.id) {
                    self.selected_id = None;
                }
            }
            UndoCommand::Modify { after, .. } => {
                if let Some(slot) = self.items.iter_mut().find(|a| a.id == after.id) {
                    *slot = after.clone();
                }
            }
        }
        self.undo_stack.push(cmd);
        self.recompute_next_step_number();
        true
    }

    fn recompute_next_step_number(&mut self) {
        let max_num = self
            .items
            .iter()
            .filter_map(|a| match a.kind {
                AnnotationKind::StepBadge { number, .. } => Some(number),
                _ => None,
            })
            .max()
            .unwrap_or(0);
        self.next_step_number = max_num + 1;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn color_hex_rgb_hsl_round_trip() {
        let red = Rgba::from_hex("#FA5151").unwrap();
        assert_eq!(red.to_hex(), "#FA5151");
        assert_eq!(red.to_rgb_string(), "rgb(250, 81, 81)");
        assert!(red.to_hsl_string().starts_with("hsl(0,"));
        assert!(Rgba::from_hex("#ZZZZZZ").is_none());
    }

    #[test]
    fn selection_box_locks_ratio_nudges_and_flips_toolbar() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        let sel = SelectionBox::from_drag((100, 100), (300, 150), AspectLock::Square1x1, monitor);
        assert_eq!(sel.rect.width, 200);
        assert_eq!(sel.rect.height, 200);

        let mut moved = sel;
        moved.nudge(-500, 2000, monitor);
        assert_eq!(moved.rect.x, 0);
        assert_eq!(moved.rect.bottom(), 1080);

        // Near bottom edge -> toolbar flips above selection.
        let tb = moved.place_toolbar(320, 44, 8, monitor);
        assert!(tb.bottom() <= moved.rect.y);

        // Fullscreen selection -> toolbar docks inside bottom edge.
        let full = SelectionBox { rect: monitor };
        let tb_full = full.place_toolbar(320, 44, 8, monitor);
        assert!(tb_full.bottom() <= monitor.bottom());
        assert!(tb_full.y >= monitor.bottom() - 60);
    }

    #[test]
    fn undo_redo_and_step_badge_renumbering() {
        let mut doc = AnnotationDocument::new();
        let s1 = doc.add_step_badge(PointF32::new(50.0, 50.0), None, AnnotationStyle::default());
        assert_eq!(doc.next_step_number(), 2);
        let s2 = doc.add_step_badge(PointF32::new(120.0, 50.0), None, AnnotationStyle::default());
        assert_eq!(doc.next_step_number(), 3);

        assert!(doc.translate(s2, 20.0, 10.0));
        assert!(doc.recolor(s2, WECHAT_PALETTE[2]));
        assert_eq!(doc.items()[1].style.color, WECHAT_PALETTE[2]);

        assert!(doc.undo());
        assert_eq!(doc.items()[1].style.color, WECHAT_PALETTE[0]);

        assert!(doc.remove(s2));
        assert_eq!(doc.next_step_number(), 2);
        assert!(doc.undo());
        assert_eq!(doc.next_step_number(), 3);
        assert!(doc.redo());
        assert_eq!(doc.items().len(), 1);
        assert_eq!(doc.items()[0].id, s1);
    }

    #[test]
    fn hit_test_and_angle_snap() {
        let mut doc = AnnotationDocument::new();
        let id = doc.add(
            AnnotationKind::Arrow {
                start: PointF32::new(10.0, 10.0),
                end: PointF32::new(110.0, 10.0),
                style: ArrowStyle::WeChatTapered,
            },
            AnnotationStyle::default(),
        );
        assert_eq!(doc.hit_test_top(PointF32::new(60.0, 12.0), 4.0), Some(id));
        assert_eq!(doc.hit_test_top(PointF32::new(60.0, 60.0), 4.0), None);

        let snapped = snap_angle_15deg(PointF32::new(0.0, 0.0), PointF32::new(100.0, 4.0));
        assert!(snapped.y.abs() < 0.01);

        let smoothed = smooth_polyline(
            &[
                PointF32::new(0.0, 0.0),
                PointF32::new(10.0, 0.2),
                PointF32::new(20.0, 15.0),
                PointF32::new(40.0, 15.0),
            ],
            1.0,
        );
        assert!(smoothed.len() >= 4);
    }

    #[test]
    fn from_hex_handles_multibyte_utf8_without_panicking() {
        assert!(Rgba::from_hex("你好").is_none());
        assert!(Rgba::from_hex("#你好").is_none());
        assert!(Rgba::from_hex("🚀ab").is_none());
    }

    #[test]
    fn resize_edge_preserves_opposite_anchor_under_aspect_lock() {
        let bounds = RectI32::new(0, 0, 500, 400);
        let base = SelectionBox {
            rect: RectI32::new(100, 100, 160, 90),
        };

        // TopLeft keeps BottomRight (260, 190) anchored.
        let mut tl = base;
        tl.resize_edge(
            ResizeHandle::TopLeft,
            -32,
            -18,
            AspectLock::Ratio16x9,
            bounds,
        );
        assert_eq!(tl.rect.right(), 260);
        assert_eq!(tl.rect.bottom(), 190);
        assert!(((tl.rect.width as f64 / tl.rect.height as f64) - (16.0 / 9.0)).abs() < 0.05);

        // BottomRight clamped against right edge keeps TopLeft (100, 100) anchored & ratio intact.
        let mut br = base;
        br.resize_edge(
            ResizeHandle::BottomRight,
            900,
            900,
            AspectLock::Ratio16x9,
            bounds,
        );
        assert_eq!(br.rect.x, 100);
        assert_eq!(br.rect.y, 100);
        assert!(br.rect.right() <= bounds.right());
        assert!(br.rect.bottom() <= bounds.bottom());
        assert!(((br.rect.width as f64 / br.rect.height as f64) - (16.0 / 9.0)).abs() < 0.05);

        // Left edge keeps Right (260) anchored.
        let mut left = base;
        left.resize_edge(ResizeHandle::Left, -80, 0, AspectLock::Square1x1, bounds);
        assert_eq!(left.rect.right(), 260);
        assert_eq!(left.rect.width, left.rect.height);

        // Bottom edge keeps Top (100) anchored.
        let mut bot = base;
        bot.resize_edge(ResizeHandle::Bottom, 0, 50, AspectLock::Square1x1, bounds);
        assert_eq!(bot.rect.y, 100);
        assert_eq!(bot.rect.width, bot.rect.height);
    }

    #[test]
    fn hollow_shapes_hit_border_only_and_multiline_text_grows_height() {
        let hollow_rect = Annotation {
            id: 1,
            kind: AnnotationKind::Rect {
                rect: RectI32::new(100, 100, 200, 100),
            },
            style: AnnotationStyle::default(),
        };
        assert!(!hollow_rect.hit_test(PointF32::new(200.0, 150.0), 4.0));
        assert!(hollow_rect.hit_test(PointF32::new(100.0, 150.0), 4.0));

        let mut filled_rect = hollow_rect.clone();
        filled_rect.style.filled = true;
        assert!(filled_rect.hit_test(PointF32::new(200.0, 150.0), 4.0));

        let hollow_ellipse = Annotation {
            id: 2,
            kind: AnnotationKind::Ellipse {
                rect: RectI32::new(100, 100, 200, 100),
            },
            style: AnnotationStyle::default(),
        };
        assert!(!hollow_ellipse.hit_test(PointF32::new(200.0, 150.0), 4.0));
        assert!(hollow_ellipse.hit_test(PointF32::new(200.0, 100.0), 4.0));
        // Bounding-box corner outside ellipse must miss.
        assert!(!hollow_ellipse.hit_test(PointF32::new(102.0, 102.0), 4.0));

        let one_line = Annotation {
            id: 3,
            kind: AnnotationKind::Text {
                pos: PointF32::new(0.0, 0.0),
                content: "hello".into(),
            },
            style: AnnotationStyle::default(),
        };
        let three_lines = Annotation {
            id: 4,
            kind: AnnotationKind::Text {
                pos: PointF32::new(0.0, 0.0),
                content: "a\nhello world\nc".into(),
            },
            style: AnnotationStyle::default(),
        };
        assert!(three_lines.bounding_box().height >= one_line.bounding_box().height * 2 + 10);
        assert!(three_lines.bounding_box().width > one_line.bounding_box().width);
    }

    #[test]
    fn translate_live_and_commit_modify_coalesce_into_single_undo() {
        let mut doc = AnnotationDocument::new();
        let id = doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(10, 20, 40, 30),
            },
            AnnotationStyle::default(),
        );
        let before = doc.get(id).unwrap().clone();
        assert!(doc.translate_live(id, 5.0, 3.0));
        assert!(doc.translate_live(id, 7.0, 2.0));
        assert!(doc.commit_modify(before));

        assert_eq!(
            doc.get(id).unwrap().bounding_box(),
            RectI32::new(22, 25, 40, 30)
        );
        // A single undo reverts the entire drag back to (10, 20).
        assert!(doc.undo());
        assert_eq!(
            doc.get(id).unwrap().bounding_box(),
            RectI32::new(10, 20, 40, 30)
        );
        assert!(doc.redo());
        assert_eq!(
            doc.get(id).unwrap().bounding_box(),
            RectI32::new(22, 25, 40, 30)
        );
    }

    #[test]
    fn add_batch_undoes_and_redoes_atomically() {
        let mut doc = AnnotationDocument::new();
        let style = AnnotationStyle::default();
        let ids = doc.add_batch(vec![
            (
                AnnotationKind::Mosaic {
                    mode: MosaicMode::GaussianBlur,
                    shape: MosaicShape::Rect(RectI32::new(10, 10, 80, 20)),
                    intensity: 12.0,
                },
                style.clone(),
            ),
            (
                AnnotationKind::Mosaic {
                    mode: MosaicMode::GaussianBlur,
                    shape: MosaicShape::Rect(RectI32::new(10, 40, 90, 20)),
                    intensity: 12.0,
                },
                style,
            ),
        ]);
        assert_eq!(ids.len(), 2);
        assert_eq!(doc.items().len(), 2);
        assert!(doc.undo());
        assert!(doc.items().is_empty());
        assert!(doc.redo());
        assert_eq!(doc.items().len(), 2);
    }

    #[test]
    fn selection_box_hit_test_handle_covers_all_handles_body_misses_and_overlap_priority() {
        let sel = SelectionBox {
            rect: RectI32::new(100, 200, 80, 60),
        };
        let radius = 6;

        // Exact centers and radius boundaries for all 8 corner and edge handles.
        assert_eq!(
            sel.hit_test_handle(100, 200, radius),
            Some(ResizeHandle::TopLeft)
        );
        assert_eq!(
            sel.hit_test_handle(106, 194, radius),
            Some(ResizeHandle::TopLeft)
        );
        assert_eq!(
            sel.hit_test_handle(140, 200, radius),
            Some(ResizeHandle::Top)
        );
        assert_eq!(
            sel.hit_test_handle(180, 200, radius),
            Some(ResizeHandle::TopRight)
        );
        assert_eq!(
            sel.hit_test_handle(180, 230, radius),
            Some(ResizeHandle::Right)
        );
        assert_eq!(
            sel.hit_test_handle(180, 260, radius),
            Some(ResizeHandle::BottomRight)
        );
        assert_eq!(
            sel.hit_test_handle(140, 260, radius),
            Some(ResizeHandle::Bottom)
        );
        assert_eq!(
            sel.hit_test_handle(100, 260, radius),
            Some(ResizeHandle::BottomLeft)
        );
        assert_eq!(
            sel.hit_test_handle(100, 230, radius),
            Some(ResizeHandle::Left)
        );

        // Interior point outside all handle radii hits Body.
        assert_eq!(
            sel.hit_test_handle(140, 230, radius),
            Some(ResizeHandle::Body)
        );
        // Point just outside TopLeft handle radius but inside rect hits Body.
        assert_eq!(
            sel.hit_test_handle(107, 207, radius),
            Some(ResizeHandle::Body)
        );

        // Exterior points outside handle radii miss.
        assert_eq!(sel.hit_test_handle(93, 200, radius), None);
        assert_eq!(sel.hit_test_handle(187, 230, radius), None);
        assert_eq!(sel.hit_test_handle(140, 267, radius), None);
        assert_eq!(sel.hit_test_handle(10, 10, radius), None);

        // Handle overlap priority: corners/handles listed earlier win when radii overlap.
        let tiny = SelectionBox {
            rect: RectI32::new(50, 50, 4, 4),
        };
        // (52, 50) is within radius 5 of TopLeft (50, 50), Top (52, 50), and TopRight (54, 50).
        assert_eq!(tiny.hit_test_handle(52, 50, 5), Some(ResizeHandle::TopLeft));
        // (55, 50) is outside TopLeft (dx=5 ok -> use 56,50: dx=6 from TopLeft, dx=4 from Top).
        assert_eq!(tiny.hit_test_handle(56, 50, 5), Some(ResizeHandle::Top));
        // (59, 50) is outside TopLeft and Top, within TopRight (54, 50) and Right (54, 52).
        assert_eq!(
            tiny.hit_test_handle(59, 50, 5),
            Some(ResizeHandle::TopRight)
        );
        // (59, 57) is within Right (54, 52) and BottomRight (54, 54); Right comes before BottomRight.
        assert_eq!(tiny.hit_test_handle(59, 57, 5), Some(ResizeHandle::Right));
        // (54, 59) is within BottomRight (54, 54) and Bottom (52, 54); BottomRight wins.
        assert_eq!(
            tiny.hit_test_handle(54, 59, 5),
            Some(ResizeHandle::BottomRight)
        );
        // (52, 59) with radius 1 misses BottomRight (dx=2) and BottomLeft (dx=2), hits Bottom.
        assert_eq!(tiny.hit_test_handle(52, 55, 1), Some(ResizeHandle::Bottom));
        // (49, 54) with radius 2 hits BottomLeft (50, 54) before Left (50, 52).
        assert_eq!(
            tiny.hit_test_handle(49, 54, 2),
            Some(ResizeHandle::BottomLeft)
        );
    }

    #[test]
    fn resize_edge_free_aspect_clamps_min_size_monitor_bounds_and_nudges_body() {
        let bounds = RectI32::new(0, 0, 400, 300);
        let base = SelectionBox {
            rect: RectI32::new(100, 80, 120, 60),
        };

        // Body handle delegates to nudge and clamps within bounds.
        let mut body = base;
        body.resize_edge(ResizeHandle::Body, 500, -200, AspectLock::Free, bounds);
        assert_eq!(body.rect, RectI32::new(280, 0, 120, 60));

        // Normal AspectLock::Free drags on Right, Top, TopRight, and BottomLeft.
        let mut right = base;
        right.resize_edge(ResizeHandle::Right, 40, 25, AspectLock::Free, bounds);
        assert_eq!(right.rect, RectI32::new(100, 80, 160, 60));

        let mut top = base;
        top.resize_edge(ResizeHandle::Top, 15, -30, AspectLock::Free, bounds);
        assert_eq!(top.rect, RectI32::new(100, 50, 120, 90));

        let mut top_right = base;
        top_right.resize_edge(ResizeHandle::TopRight, 30, -20, AspectLock::Free, bounds);
        assert_eq!(top_right.rect, RectI32::new(100, 60, 150, 80));

        let mut bottom_left = base;
        bottom_left.resize_edge(ResizeHandle::BottomLeft, -25, 35, AspectLock::Free, bounds);
        assert_eq!(bottom_left.rect, RectI32::new(75, 80, 145, 95));

        // Inverted drag on unanchored Left edge (!anchor_left) clamps width to min_size=1 at right=220.
        let mut inv_left = base;
        inv_left.resize_edge(ResizeHandle::Left, 200, 0, AspectLock::Free, bounds);
        assert_eq!(inv_left.rect, RectI32::new(219, 80, 1, 60));

        // Inverted drag on anchored Right edge (anchor_left) clamps width to min_size=1 at left=100.
        let mut inv_right = base;
        inv_right.resize_edge(ResizeHandle::Right, -200, 0, AspectLock::Free, bounds);
        assert_eq!(inv_right.rect, RectI32::new(100, 80, 1, 60));

        // Inverted drag on unanchored Top edge (!anchor_top) clamps height to min_size=1 at bottom=140.
        let mut inv_top = base;
        inv_top.resize_edge(ResizeHandle::Top, 0, 200, AspectLock::Free, bounds);
        assert_eq!(inv_top.rect, RectI32::new(100, 139, 120, 1));

        // Inverted drag on anchored Bottom edge (anchor_top) clamps height to min_size=1 at top=80.
        let mut inv_bottom = base;
        inv_bottom.resize_edge(ResizeHandle::Bottom, 0, -200, AspectLock::Free, bounds);
        assert_eq!(inv_bottom.rect, RectI32::new(100, 80, 120, 1));

        // Inverted corner drags clamp both axes simultaneously.
        let mut inv_tr = base;
        inv_tr.resize_edge(ResizeHandle::TopRight, -300, 300, AspectLock::Free, bounds);
        assert_eq!(inv_tr.rect, RectI32::new(100, 139, 1, 1));

        let mut inv_bl = base;
        inv_bl.resize_edge(
            ResizeHandle::BottomLeft,
            300,
            -300,
            AspectLock::Free,
            bounds,
        );
        assert_eq!(inv_bl.rect, RectI32::new(219, 80, 1, 1));

        // Monitor clamping on all four edges.
        let mut clamp_tl = base;
        clamp_tl.resize_edge(ResizeHandle::TopLeft, -500, -500, AspectLock::Free, bounds);
        assert_eq!(clamp_tl.rect, RectI32::new(0, 0, 220, 140));

        let mut clamp_br = base;
        clamp_br.resize_edge(
            ResizeHandle::BottomRight,
            500,
            500,
            AspectLock::Free,
            bounds,
        );
        assert_eq!(clamp_br.rect, RectI32::new(100, 80, 300, 220));
    }

    #[test]
    fn resize_edge_aspect_lock_covers_remaining_handles_and_bounds_clamping() {
        let bounds = RectI32::new(0, 0, 400, 300);
        let base = SelectionBox {
            rect: RectI32::new(100, 100, 120, 90),
        };

        // Right handle with Ratio4x3 hits h > max_h clamp when dragged far right.
        let mut right = base;
        right.resize_edge(ResizeHandle::Right, 280, 0, AspectLock::Ratio4x3, bounds);
        assert_eq!(right.rect.x, 100);
        assert_eq!(right.rect.y, 100);
        assert!(right.rect.right() <= bounds.right());
        assert!(right.rect.bottom() <= bounds.bottom());
        assert!(((right.rect.width as f64 / right.rect.height as f64) - (4.0 / 3.0)).abs() < 0.05);

        // Top handle with Ratio16x9 hits w > max_w clamp when dragged upward.
        let mut top = SelectionBox {
            rect: RectI32::new(260, 150, 80, 45),
        };
        top.resize_edge(ResizeHandle::Top, 0, -140, AspectLock::Ratio16x9, bounds);
        assert_eq!(top.rect.x, 260);
        assert_eq!(top.rect.bottom(), 195);
        assert!(top.rect.right() <= bounds.right());
        assert!(top.rect.y >= bounds.y);
        assert!(((top.rect.width as f64 / top.rect.height as f64) - (16.0 / 9.0)).abs() < 0.05);

        // TopRight handle keeps BottomLeft (100, 190) anchored and takes the height-limited branch.
        let mut tr = base;
        tr.resize_edge(
            ResizeHandle::TopRight,
            120,
            20,
            AspectLock::Square1x1,
            bounds,
        );
        assert_eq!(tr.rect.x, 100);
        assert_eq!(tr.rect.bottom(), 190);
        assert_eq!(tr.rect.width, tr.rect.height);

        // BottomLeft handle keeps TopRight (220, 100) anchored.
        let mut bl = base;
        bl.resize_edge(
            ResizeHandle::BottomLeft,
            -40,
            30,
            AspectLock::Ratio4x3,
            bounds,
        );
        assert_eq!(bl.rect.right(), 220);
        assert_eq!(bl.rect.y, 100);
        assert!(((bl.rect.width as f64 / bl.rect.height as f64) - (4.0 / 3.0)).abs() < 0.05);
    }

    #[test]
    fn points_bounds_handles_empty_single_fractional_and_multi_point_slices() {
        assert_eq!(points_bounds(&[]), RectI32::new(0, 0, 0, 0));

        assert_eq!(
            points_bounds(&[PointF32::new(10.3, 20.7)]),
            RectI32::new(10, 20, 1, 1)
        );

        assert_eq!(
            points_bounds(&[PointF32::new(10.0, 20.0)]),
            RectI32::new(10, 20, 0, 0)
        );

        assert_eq!(
            points_bounds(&[
                PointF32::new(5.2, -3.4),
                PointF32::new(-1.8, 12.1),
                PointF32::new(9.9, 4.0),
            ]),
            RectI32::new(-2, -4, 12, 17)
        );
    }

    #[test]
    fn annotation_geometry_bounding_box_translate_and_hit_test_across_shapes() {
        let style = AnnotationStyle::default();

        // Arrow (reversed coordinates + translate + hit_test + zero-length segment).
        let mut arrow = Annotation {
            id: 1,
            kind: AnnotationKind::Arrow {
                start: PointF32::new(80.4, 50.6),
                end: PointF32::new(20.2, 10.4),
                style: ArrowStyle::Classic,
            },
            style: style.clone(),
        };
        assert_eq!(arrow.bounding_box(), RectI32::new(20, 10, 60, 41));
        assert!(arrow.hit_test(PointF32::new(50.0, 30.0), 4.0));
        assert!(!arrow.hit_test(PointF32::new(50.0, 90.0), 4.0));
        arrow.translate(10.0, -5.0);
        assert_eq!(arrow.bounding_box(), RectI32::new(30, 5, 60, 41));
        assert!(arrow.hit_test(PointF32::new(60.0, 25.0), 4.0));

        // Line including zero-length segment (point_to_segment_dist len_sq <= 1e-6).
        let mut line = Annotation {
            id: 2,
            kind: AnnotationKind::Line {
                start: PointF32::new(10.0, 20.0),
                end: PointF32::new(60.0, 20.0),
            },
            style: style.clone(),
        };
        assert_eq!(line.bounding_box(), RectI32::new(10, 20, 50, 0));
        assert!(line.hit_test(PointF32::new(35.0, 22.0), 4.0));
        assert!(!line.hit_test(PointF32::new(35.0, 40.0), 4.0));
        line.translate(5.0, 15.0);
        assert_eq!(line.bounding_box(), RectI32::new(15, 35, 50, 0));

        let zero_len_line = Annotation {
            id: 3,
            kind: AnnotationKind::Line {
                start: PointF32::new(40.0, 40.0),
                end: PointF32::new(40.0, 40.0),
            },
            style: style.clone(),
        };
        assert!(zero_len_line.hit_test(PointF32::new(42.0, 41.0), 4.0));
        assert!(!zero_len_line.hit_test(PointF32::new(60.0, 40.0), 4.0));

        // Freehand: empty, single-point, and multi-point strokes.
        let empty_freehand = Annotation {
            id: 4,
            kind: AnnotationKind::Freehand(vec![]),
            style: style.clone(),
        };
        assert_eq!(empty_freehand.bounding_box(), RectI32::new(0, 0, 0, 0));
        assert!(!empty_freehand.hit_test(PointF32::new(0.0, 0.0), 10.0));

        let single_freehand = Annotation {
            id: 5,
            kind: AnnotationKind::Freehand(vec![PointF32::new(30.2, 40.8)]),
            style: style.clone(),
        };
        assert_eq!(single_freehand.bounding_box(), RectI32::new(30, 40, 1, 1));
        assert!(single_freehand.hit_test(PointF32::new(32.0, 41.0), 4.0));
        assert!(!single_freehand.hit_test(PointF32::new(50.0, 41.0), 4.0));

        let mut multi_freehand = Annotation {
            id: 6,
            kind: AnnotationKind::Freehand(vec![
                PointF32::new(0.0, 0.0),
                PointF32::new(20.0, 0.0),
                PointF32::new(20.0, 20.0),
            ]),
            style: style.clone(),
        };
        assert_eq!(multi_freehand.bounding_box(), RectI32::new(0, 0, 20, 20));
        assert!(multi_freehand.hit_test(PointF32::new(20.0, 10.0), 4.0));
        assert!(!multi_freehand.hit_test(PointF32::new(0.0, 20.0), 4.0));
        multi_freehand.translate(10.0, 5.0);
        assert_eq!(multi_freehand.bounding_box(), RectI32::new(10, 5, 20, 20));

        // Highlighter.
        let mut highlighter = Annotation {
            id: 7,
            kind: AnnotationKind::Highlighter(vec![
                PointF32::new(10.5, 10.5),
                PointF32::new(50.2, 10.5),
            ]),
            style: style.clone(),
        };
        assert_eq!(highlighter.bounding_box(), RectI32::new(10, 10, 41, 1));
        assert!(highlighter.hit_test(PointF32::new(30.0, 12.0), 4.0));
        assert!(!highlighter.hit_test(PointF32::new(30.0, 30.0), 4.0));
        highlighter.translate(0.0, 20.0);
        assert_eq!(highlighter.bounding_box(), RectI32::new(10, 30, 41, 1));

        // MosaicShape::Brush.
        let mut mosaic_brush = Annotation {
            id: 8,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(vec![PointF32::new(5.0, 5.0), PointF32::new(25.0, 25.0)]),
                intensity: 10.0,
            },
            style: style.clone(),
        };
        assert_eq!(mosaic_brush.bounding_box(), RectI32::new(5, 5, 20, 20));
        assert!(mosaic_brush.hit_test(PointF32::new(15.0, 15.0), 4.0));
        assert!(!mosaic_brush.hit_test(PointF32::new(5.0, 25.0), 4.0));
        mosaic_brush.translate(10.0, 10.0);
        assert_eq!(mosaic_brush.bounding_box(), RectI32::new(15, 15, 20, 20));

        // MosaicShape::Rect.
        let mut mosaic_rect = Annotation {
            id: 9,
            kind: AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Rect(RectI32::new(10, 20, 60, 30)),
                intensity: 8.0,
            },
            style: style.clone(),
        };
        assert_eq!(mosaic_rect.bounding_box(), RectI32::new(10, 20, 60, 30));
        assert!(mosaic_rect.hit_test(PointF32::new(40.0, 35.0), 4.0));
        assert!(!mosaic_rect.hit_test(PointF32::new(100.0, 35.0), 4.0));
        mosaic_rect.translate(-5.0, 10.0);
        assert_eq!(mosaic_rect.bounding_box(), RectI32::new(5, 30, 60, 30));

        // Text: bounding_box, translate, and hit_test.
        let mut text = Annotation {
            id: 10,
            kind: AnnotationKind::Text {
                pos: PointF32::new(50.0, 60.0),
                content: "hello".into(),
            },
            style: style.clone(),
        };
        let text_bb = text.bounding_box();
        assert_eq!(text_bb.x, 50);
        assert_eq!(text_bb.y, 60);
        assert!(text.hit_test(PointF32::new(60.0, 70.0), 4.0));
        assert!(!text.hit_test(PointF32::new(300.0, 300.0), 4.0));
        text.translate(15.0, -10.0);
        assert_eq!(text.bounding_box().x, 65);
        assert_eq!(text.bounding_box().y, 50);

        // StepBadge without tail.
        let mut badge_no_tail = Annotation {
            id: 11,
            kind: AnnotationKind::StepBadge {
                center: PointF32::new(100.0, 100.0),
                number: 1,
                tail: None,
            },
            style: style.clone(),
        };
        assert_eq!(badge_no_tail.bounding_box(), RectI32::new(87, 87, 26, 26));
        assert!(badge_no_tail.hit_test(PointF32::new(100.0, 100.0), 4.0));
        assert!(!badge_no_tail.hit_test(PointF32::new(150.0, 100.0), 4.0));
        badge_no_tail.translate(20.0, -10.0);
        assert_eq!(badge_no_tail.bounding_box(), RectI32::new(107, 77, 26, 26));

        // StepBadge with tail extending outside badge bounds.
        let mut badge_with_tail = Annotation {
            id: 12,
            kind: AnnotationKind::StepBadge {
                center: PointF32::new(100.0, 100.0),
                number: 2,
                tail: Some(PointF32::new(160.0, 140.0)),
            },
            style: style.clone(),
        };
        assert_eq!(
            badge_with_tail.bounding_box(),
            RectI32::from_corners(87, 87, 160, 140)
        );
        assert!(badge_with_tail.hit_test(PointF32::new(158.0, 138.0), 4.0));
        assert!(!badge_with_tail.hit_test(PointF32::new(200.0, 200.0), 4.0));
        badge_with_tail.translate(-10.0, 15.0);
        assert_eq!(
            badge_with_tail.bounding_box(),
            RectI32::from_corners(77, 102, 150, 155)
        );

        // Degenerate/small Rect and Ellipse hit-test edge cases.
        let tiny_rect = Annotation {
            id: 13,
            kind: AnnotationKind::Rect {
                rect: RectI32::new(10, 10, 4, 4),
            },
            style: style.clone(),
        };
        assert!(tiny_rect.hit_test(PointF32::new(12.0, 12.0), 4.0));

        let zero_ellipse = Annotation {
            id: 14,
            kind: AnnotationKind::Ellipse {
                rect: RectI32::new(10, 10, 0, 20),
            },
            style: style.clone(),
        };
        assert!(zero_ellipse.hit_test(PointF32::new(10.0, 20.0), 4.0));

        let mut filled_ellipse = Annotation {
            id: 15,
            kind: AnnotationKind::Ellipse {
                rect: RectI32::new(100, 100, 80, 60),
            },
            style: style.clone(),
        };
        filled_ellipse.style.filled = true;
        assert!(filled_ellipse.hit_test(PointF32::new(140.0, 130.0), 4.0));

        let tiny_ellipse = Annotation {
            id: 16,
            kind: AnnotationKind::Ellipse {
                rect: RectI32::new(10, 10, 6, 6),
            },
            style,
        };
        assert!(tiny_ellipse.hit_test(PointF32::new(13.0, 13.0), 4.0));
    }

    #[test]
    fn update_text_validates_target_noops_and_clears_redo_stack() {
        let mut doc = AnnotationDocument::new();
        let rect_id = doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(0, 0, 50, 50),
            },
            AnnotationStyle::default(),
        );
        let text_id = doc.add(
            AnnotationKind::Text {
                pos: PointF32::new(10.0, 10.0),
                content: "initial".into(),
            },
            AnnotationStyle::default(),
        );
        let extra_id = doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(60, 60, 20, 20),
            },
            AnnotationStyle::default(),
        );

        // Populate redo stack so we can verify no-op calls preserve it and valid updates clear it.
        assert!(doc.remove(extra_id));
        assert!(doc.undo());
        assert!(doc.can_redo());

        // Missing ID returns false and leaves redo stack intact.
        assert!(!doc.update_text(9999, "missing"));
        assert!(doc.can_redo());

        // Non-text item returns false and leaves redo stack intact.
        assert!(!doc.update_text(rect_id, "not text"));
        assert!(doc.can_redo());

        // Identical content is a no-op and leaves redo stack intact.
        assert!(!doc.update_text(text_id, "initial"));
        assert!(doc.can_redo());

        // Valid update mutates content, pushes Modify, and clears redo stack.
        assert!(doc.update_text(text_id, "updated"));
        assert!(!doc.can_redo());
        assert_eq!(
            doc.get(text_id).unwrap().kind,
            AnnotationKind::Text {
                pos: PointF32::new(10.0, 10.0),
                content: "updated".into(),
            }
        );

        // Undo reverts text; redo reapplies it.
        assert!(doc.undo());
        assert_eq!(
            doc.get(text_id).unwrap().kind,
            AnnotationKind::Text {
                pos: PointF32::new(10.0, 10.0),
                content: "initial".into(),
            }
        );
        assert!(doc.redo());
        assert_eq!(
            doc.get(text_id).unwrap().kind,
            AnnotationKind::Text {
                pos: PointF32::new(10.0, 10.0),
                content: "updated".into(),
            }
        );
    }

    #[test]
    fn undo_and_redo_add_clears_selection_and_restores_order_and_step_number() {
        let mut doc = AnnotationDocument::new();
        assert!(!doc.undo());
        assert!(!doc.redo());

        let s1 = doc.add_step_badge(PointF32::new(10.0, 10.0), None, AnnotationStyle::default());
        let rect_id = doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(20, 20, 30, 30),
            },
            AnnotationStyle::default(),
        );
        let s2 = doc.add_step_badge(
            PointF32::new(80.0, 80.0),
            Some(PointF32::new(100.0, 100.0)),
            AnnotationStyle::default(),
        );
        assert_eq!(doc.next_step_number(), 3);

        // Selecting the most recently added item and undoing Add clears selected_id and updates next_step_number.
        doc.set_selected(Some(s2));
        assert_eq!(doc.selected_id(), Some(s2));
        assert!(doc.undo());
        assert_eq!(doc.selected_id(), None);
        assert_eq!(doc.next_step_number(), 2);
        assert_eq!(
            doc.items().iter().map(|a| a.id).collect::<Vec<_>>(),
            vec![s1, rect_id]
        );

        // Undoing another Add while a different item is selected keeps that selection intact.
        doc.set_selected(Some(s1));
        assert!(doc.undo());
        assert_eq!(doc.selected_id(), Some(s1));
        assert_eq!(
            doc.items().iter().map(|a| a.id).collect::<Vec<_>>(),
            vec![s1]
        );

        // Redoing both Add commands restores original item order and next_step_number.
        assert!(doc.redo());
        assert_eq!(
            doc.items().iter().map(|a| a.id).collect::<Vec<_>>(),
            vec![s1, rect_id]
        );
        assert_eq!(doc.next_step_number(), 2);

        assert!(doc.redo());
        assert_eq!(
            doc.items().iter().map(|a| a.id).collect::<Vec<_>>(),
            vec![s1, rect_id, s2]
        );
        assert_eq!(doc.next_step_number(), 3);
        assert!(!doc.can_redo());
    }

    #[test]
    fn update_style_supports_undo_redo_and_ignores_noops() {
        let mut doc = AnnotationDocument::new();
        let initial = AnnotationStyle::default();
        let id = doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(10, 20, 100, 80),
            },
            initial.clone(),
        );
        // Add + undo a dummy item to populate redo stack and verify no-op preserves it.
        let dummy = doc.add(
            AnnotationKind::Line {
                start: PointF32::new(0.0, 0.0),
                end: PointF32::new(10.0, 10.0),
            },
            initial.clone(),
        );
        assert!(doc.undo());
        assert!(doc.can_redo());
        assert!(!doc.update_style(999, initial.clone()));
        assert!(!doc.update_style(id, initial.clone()));
        assert!(doc.can_redo());
        let _ = dummy;

        let mut updated = initial.clone();
        updated.stroke_width = 6.0;
        updated.dashed = true;
        updated.filled = true;
        updated.corner_radius = 10.0;
        updated.font_size = 28.0;

        assert!(doc.update_style(id, updated.clone()));
        assert!(!doc.can_redo());
        assert_eq!(doc.get(id).unwrap().style, updated);

        assert!(doc.undo());
        assert_eq!(doc.get(id).unwrap().style, initial);

        assert!(doc.redo());
        assert_eq!(doc.get(id).unwrap().style, updated);
    }

    #[test]
    fn annotation_handles_and_resize_handle_live_cover_shapes_and_endpoints() {
        let mut doc = AnnotationDocument::new();

        // 1. Rect corner handles + Shift square lock + single undo step.
        let rect_id = doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(100, 100, 80, 40),
            },
            AnnotationStyle::default(),
        );
        let rect_before = doc.get(rect_id).unwrap().clone();
        assert_eq!(rect_before.handles().len(), 4);
        assert_eq!(
            rect_before.hit_test_handle(PointF32::new(180.0, 140.0), 6.0),
            Some(AnnotationHandle::BottomRight)
        );
        let anchor = rect_before
            .handle_anchor(AnnotationHandle::BottomRight)
            .unwrap();
        assert_eq!(anchor, PointF32::new(100.0, 100.0));
        assert!(doc.resize_handle_live(
            rect_id,
            AnnotationHandle::BottomRight,
            anchor,
            PointF32::new(220.0, 160.0),
            true,
        ));
        assert_eq!(
            doc.get(rect_id).unwrap().kind,
            AnnotationKind::Rect {
                rect: RectI32::new(100, 100, 120, 120),
            }
        );
        assert!(doc.commit_modify(rect_before.clone()));
        assert!(doc.undo());
        assert_eq!(doc.get(rect_id).unwrap().kind, rect_before.kind);
        assert!(doc.redo());

        // 2. Rectangular Mosaic corner handle resize.
        let mosaic_id = doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(20, 20, 40, 30)),
                intensity: 12.0,
            },
            AnnotationStyle::default(),
        );
        let mosaic_before = doc.get(mosaic_id).unwrap().clone();
        assert_eq!(mosaic_before.handles().len(), 4);
        let m_anchor = mosaic_before
            .handle_anchor(AnnotationHandle::TopLeft)
            .unwrap();
        assert!(doc.resize_handle_live(
            mosaic_id,
            AnnotationHandle::TopLeft,
            m_anchor,
            PointF32::new(10.0, 10.0),
            false,
        ));
        assert_eq!(
            doc.get(mosaic_id).unwrap().kind,
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(10, 10, 50, 40)),
                intensity: 12.0,
            }
        );

        // 3. Arrow endpoint handle with Shift 15-deg snap.
        let arrow_id = doc.add(
            AnnotationKind::Arrow {
                start: PointF32::new(50.0, 50.0),
                end: PointF32::new(150.0, 50.0),
                style: ArrowStyle::WeChatTapered,
            },
            AnnotationStyle::default(),
        );
        let arrow_before = doc.get(arrow_id).unwrap().clone();
        assert_eq!(arrow_before.handles().len(), 2);
        assert_eq!(
            arrow_before.hit_test_handle(PointF32::new(150.0, 50.0), 6.0),
            Some(AnnotationHandle::End)
        );
        let a_anchor = arrow_before.handle_anchor(AnnotationHandle::End).unwrap();
        assert!(doc.resize_handle_live(
            arrow_id,
            AnnotationHandle::End,
            a_anchor,
            PointF32::new(150.0, 54.0),
            true,
        ));
        if let AnnotationKind::Arrow { end, .. } = doc.get(arrow_id).unwrap().kind {
            assert!((end.y - 50.0).abs() < 1e-3);
        } else {
            panic!("expected Arrow");
        }

        // 4. StepBadge tail handle.
        let badge_id = doc.add_step_badge(
            PointF32::new(60.0, 60.0),
            Some(PointF32::new(90.0, 90.0)),
            AnnotationStyle::default(),
        );
        let badge_before = doc.get(badge_id).unwrap().clone();
        assert_eq!(badge_before.handles().len(), 1);
        assert_eq!(
            badge_before.hit_test_handle(PointF32::new(90.0, 90.0), 6.0),
            Some(AnnotationHandle::StepTail)
        );
        let b_anchor = badge_before
            .handle_anchor(AnnotationHandle::StepTail)
            .unwrap();
        assert!(doc.resize_handle_live(
            badge_id,
            AnnotationHandle::StepTail,
            b_anchor,
            PointF32::new(110.0, 75.0),
            false,
        ));
        assert!(matches!(
            doc.get(badge_id).unwrap().kind,
            AnnotationKind::StepBadge {
                tail: Some(t),
                ..
            } if t == PointF32::new(110.0, 75.0)
        ));

        // 5. Freehand / Brush Mosaic / Text expose no resize handles.
        let freehand_id = doc.add(
            AnnotationKind::Freehand(vec![PointF32::new(0.0, 0.0), PointF32::new(10.0, 10.0)]),
            AnnotationStyle::default(),
        );
        assert!(doc.get(freehand_id).unwrap().handles().is_empty());
    }
}
