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

    /// Commits a single `UndoCommand::Modify` after one or more `translate_live` calls.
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
}
