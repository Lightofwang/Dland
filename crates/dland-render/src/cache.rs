//! Cross-platform caching primitives and transform helpers for `dland-render`.
//!
//! Kept free of Win32/Direct2D types so unit tests exercise quantization, bounded LRU eviction,
//! cover-revision blur invalidation, and bitmap-brush transform math on both Linux and Windows.

use std::borrow::Borrow;
use std::collections::HashMap;
use std::hash::{Hash, Hasher};

use dland_core::squircle::RectF64;

use crate::IslandFrameState;

/// Quantization resolution for squircle cache keys: 1/16 DIP (0.0625 DIP).
/// Fine enough to be visually indistinguishable across DPI scales while collapsing
/// sub-pixel floating-point noise in steady state.
pub const SQUIRCLE_QUANT_SCALE: f64 = 16.0;

/// Maximum number of cached squircle geometries held by `DCompRenderer`.
/// Steady-state frames use at most 4 shapes (`body_rect`, `split_rect`, toolbar shadow,
/// toolbar shell); 32 slots keep recent states warm without unbounded growth during morphs.
pub const SQUIRCLE_CACHE_CAPACITY: usize = 32;

/// Quantization resolution for text layout cache keys: 1/4 DIP (0.25 DIP).
/// Collapses sub-quarter-DIP floating-point jitter during spring animations while keeping
/// layout bounds and centering visually identical across 100%–200% DPI scales.
pub const TEXT_LAYOUT_QUANT_SCALE: f64 = 4.0;

/// Maximum number of cached DirectWrite text layouts held by `DCompRenderer`.
/// 256 slots comfortably cover all active pill, expanded panel, toolbar, and glyph strings
/// with strict bounded memory overhead.
pub const TEXT_LAYOUT_CACHE_CAPACITY: usize = 256;

/// Maximum character length eligible for resident text layout caching.
/// Longer dynamic strings (such as large clipboard previews) bypass the cache so they
/// cannot evict hot UI entries.
pub const TEXT_LAYOUT_MAX_CACHED_CHARS: usize = 256;

/// Layout box dimensions used by `measure_text` / `measure_text_width`.
pub const TEXT_MEASURE_MAX_WIDTH: f32 = 4096.0;
pub const TEXT_MEASURE_MAX_HEIGHT: f32 = 64.0;

/// Minimum advance widths (DIP) for rolling clock characters in `draw_pill_content`.
pub const CLOCK_COLON_MIN_ADVANCE: f32 = 4.5;
pub const CLOCK_DIGIT_MIN_ADVANCE: f32 = 8.0;

const MAX_QUANTIZABLE_DIP: f64 = 1_000_000.0;

fn quantize_dip(value: f64) -> i32 {
    let clamped = value.clamp(0.0, MAX_QUANTIZABLE_DIP);
    (clamped * SQUIRCLE_QUANT_SCALE).round() as i32
}

fn quantize_text_dim(value: f32) -> i32 {
    let clamped = (value as f64).clamp(0.0, MAX_QUANTIZABLE_DIP);
    ((clamped * TEXT_LAYOUT_QUANT_SCALE).round() as i32).max(1)
}

fn dequantize_text_dim(q: i32) -> f32 {
    (q as f64 / TEXT_LAYOUT_QUANT_SCALE) as f32
}

/// Translation-invariant cache key for G3 squircle geometries, keyed by quantized
/// dimensions and clamped corner radius.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct SquircleCacheKey {
    pub width_q: i32,
    pub height_q: i32,
    pub radius_q: i32,
}

impl SquircleCacheKey {
    /// Quantizes `rect`'s dimensions and `radius` (clamped to `min(w/2, h/2)`).
    /// Returns `None` for non-finite or non-positive dimensions.
    pub fn from_rect_radius(rect: RectF64, radius: f64) -> Option<Self> {
        let w = rect.width();
        let h = rect.height();
        if !w.is_finite() || !h.is_finite() || !radius.is_finite() || w <= 0.0 || h <= 0.0 {
            return None;
        }
        let clamped_r = radius.clamp(0.0, (w * 0.5).min(h * 0.5));
        Some(Self {
            width_q: quantize_dip(w),
            height_q: quantize_dip(h),
            radius_q: quantize_dip(clamped_r),
        })
    }
}

struct CacheEntry<T> {
    value: T,
    last_used: u64,
}

/// Bounded LRU cache for device-dependent squircle geometries.
pub struct BoundedGeometryCache<T> {
    capacity: usize,
    tick: u64,
    entries: HashMap<SquircleCacheKey, CacheEntry<T>>,
}

impl<T: Clone> BoundedGeometryCache<T> {
    pub fn new(capacity: usize) -> Self {
        let cap = capacity.max(1);
        Self {
            capacity: cap,
            tick: 0,
            entries: HashMap::with_capacity(cap),
        }
    }

    pub fn get_or_try_insert<E, F>(&mut self, key: SquircleCacheKey, build: F) -> Result<T, E>
    where
        F: FnOnce() -> Result<T, E>,
    {
        self.tick = self.tick.wrapping_add(1);
        let now = self.tick;
        if let Some(entry) = self.entries.get_mut(&key) {
            entry.last_used = now;
            return Ok(entry.value.clone());
        }

        let value = build()?;
        if self.entries.len() >= self.capacity
            && let Some((&evict_key, _)) = self.entries.iter().min_by_key(|(_, e)| e.last_used)
        {
            self.entries.remove(&evict_key);
        }
        self.entries.insert(
            key,
            CacheEntry {
                value: value.clone(),
                last_used: now,
            },
        );
        Ok(value)
    }

    #[cfg(test)]
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    #[cfg(test)]
    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn clear(&mut self) {
        self.entries.clear();
        self.tick = 0;
    }
}

/// Actions required to synchronize the album cover bitmap and its pre-rendered blurred backdrop.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct CoverSyncPlan {
    pub upload_cover: bool,
    pub bake_blur: bool,
}

/// Pure revision tracker governing cover upload and horizontal directional blur baking.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct CoverRevisionTracker {
    uploaded_rev: u64,
    has_cover: bool,
    blurred_rev: u64,
    has_blur: bool,
}

impl CoverRevisionTracker {
    pub fn plan_sync(&self, revision: Option<u64>, blur_available: bool) -> CoverSyncPlan {
        let Some(rev) = revision else {
            return CoverSyncPlan::default();
        };
        let upload_cover = !self.has_cover || self.uploaded_rev != rev;
        let bake_blur =
            blur_available && (upload_cover || !self.has_blur || self.blurred_rev != rev);
        CoverSyncPlan {
            upload_cover,
            bake_blur,
        }
    }

    pub fn mark_cover_uploaded(&mut self, revision: u64) {
        self.uploaded_rev = revision;
        self.has_cover = true;
        self.blurred_rev = 0;
        self.has_blur = false;
    }

    pub fn mark_blur_baked(&mut self, revision: u64) {
        self.blurred_rev = revision;
        self.has_blur = true;
    }

    pub fn invalidate_blur(&mut self) {
        self.blurred_rev = 0;
        self.has_blur = false;
    }

    pub fn clear_all(&mut self) {
        self.uploaded_rev = 0;
        self.has_cover = false;
        self.blurred_rev = 0;
        self.has_blur = false;
    }
}

/// Row-vector scale-then-translate transform mapping a source bitmap `[0..src_w]x[0..src_h]`
/// onto `fit_rect` for `ID2D1BitmapBrush::SetTransform`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BitmapBrushTransform {
    pub scale_x: f32,
    pub scale_y: f32,
    pub tx: f32,
    pub ty: f32,
}

impl BitmapBrushTransform {
    /// Applies `p * Scale(scale_x, scale_y) * Translation(tx, ty)`.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn apply(self, x: f32, y: f32) -> (f32, f32) {
        (x * self.scale_x + self.tx, y * self.scale_y + self.ty)
    }
}

pub fn compute_bitmap_brush_transform(
    fit_rect: RectF64,
    src_w: u32,
    src_h: u32,
) -> BitmapBrushTransform {
    let sw = src_w.max(1) as f32;
    let sh = src_h.max(1) as f32;
    BitmapBrushTransform {
        scale_x: (fit_rect.width() as f32 / sw).max(1e-5),
        scale_y: (fit_rect.height() as f32 / sh).max(1e-5),
        tx: fit_rect.left as f32,
        ty: fit_rect.top as f32,
    }
}

/// Pure predicate deciding whether `draw_island` needs an offscreen `PushLayer` geometric mask
/// clipped to the G3 squircle `body_geom`.
///
/// Steady-state frames whose content stays strictly inside safe inner padding (such as the
/// static clock pill, non-rolling pill activities, and non-overflowing expanded cards) return
/// `false` so they render directly to the swapchain without offscreen surface switches.
/// Any state that may touch or cross the rounded corners (morph transitions, rolling clock
/// digits, absorption radial bloom, drag-hover overlay, expanded media blurred backdrop, or
/// scrollable/clipped expanded cards) conservatively returns `true`.
pub fn needs_island_geometric_mask(state: &IslandFrameState, has_blurred_cover: bool) -> bool {
    let w = state.body_rect.width();
    let h = state.body_rect.height();
    if !w.is_finite()
        || !h.is_finite()
        || w < 80.0
        || h < 28.0
        || !state.expand_progress.is_finite()
        || !state.morph_energy.is_finite()
        || !state.absorption_pulse.is_finite()
        || !state.drop_hover_glow.is_finite()
    {
        return true;
    }

    // Active spring morphing or mid-expand/collapse crossfade & scale-shift transform.
    let t = state.expand_progress.clamp(0.0, 1.0);
    let in_expand_transition = (state.expanded && t < 0.999) || (!state.expanded && t > 0.001);
    if in_expand_transition || state.morph_energy > 0.01 {
        return true;
    }

    // Bottom-center radial absorption bloom extends below `body_rect.bottom`.
    if state.absorption_pulse > 0.01 {
        return true;
    }

    // Drag-and-drop hover banner fills a sharp rectangle over `body_rect`.
    if state.drop_hover_glow > 0.01 {
        return true;
    }

    // Rolling clock digits slide vertically past `body_rect.top` and `body_rect.bottom`.
    if state.rolling_clock_chars.iter().any(|ch| ch.is_rolling()) {
        return true;
    }

    // Expanded panels that draw full-bleed backdrops or scrollable/clipped cards near corners.
    if state.expanded {
        if state.screenshot_gallery_view.is_some() || state.shelf_view.is_some() {
            return true;
        }
        let has_media_cover_backdrop = state.show_expanded_media
            && state.media_view.is_some()
            && (has_blurred_cover || state.media_view.as_ref().is_some_and(|m| m.cover.is_some()));
        if has_media_cover_backdrop {
            return true;
        }
    }

    false
}

/// Stable identifier for each `IDWriteTextFormat` slot in `TextFormats`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(u8)]
pub enum TextFormatId {
    Title,
    Subtitle,
    Glyph,
    GlyphSmall,
    ToolbarGlyph,
    ClockBig,
    Badge,
    Caption,
    CaptionLeft,
    CaptionSmall,
    MetricValue,
}

trait TextLayoutKeyRef {
    fn key_parts(&self) -> (TextFormatId, i32, i32, &str);
}

impl Hash for dyn TextLayoutKeyRef + '_ {
    fn hash<H: Hasher>(&self, state: &mut H) {
        self.key_parts().hash(state);
    }
}

impl PartialEq for dyn TextLayoutKeyRef + '_ {
    fn eq(&self, other: &Self) -> bool {
        self.key_parts() == other.key_parts()
    }
}

impl Eq for dyn TextLayoutKeyRef + '_ {}

struct TextLayoutLookupKey<'a> {
    format: TextFormatId,
    max_width_q: i32,
    max_height_q: i32,
    text: &'a str,
}

impl TextLayoutKeyRef for TextLayoutLookupKey<'_> {
    fn key_parts(&self) -> (TextFormatId, i32, i32, &str) {
        (self.format, self.max_width_q, self.max_height_q, self.text)
    }
}

/// Owned cache key for a DirectWrite text layout, keyed by format ID, 1/4-DIP quantized
/// layout box dimensions, and text content.
#[derive(Debug, Clone)]
pub struct TextLayoutCacheKey {
    pub format: TextFormatId,
    pub max_width_q: i32,
    pub max_height_q: i32,
    pub text: String,
}

impl TextLayoutKeyRef for TextLayoutCacheKey {
    fn key_parts(&self) -> (TextFormatId, i32, i32, &str) {
        (
            self.format,
            self.max_width_q,
            self.max_height_q,
            self.text.as_str(),
        )
    }
}

impl Hash for TextLayoutCacheKey {
    fn hash<H: Hasher>(&self, state: &mut H) {
        self.key_parts().hash(state);
    }
}

impl PartialEq for TextLayoutCacheKey {
    fn eq(&self, other: &Self) -> bool {
        self.key_parts() == other.key_parts()
    }
}

impl Eq for TextLayoutCacheKey {}

impl<'a> Borrow<dyn TextLayoutKeyRef + 'a> for TextLayoutCacheKey {
    fn borrow(&self) -> &(dyn TextLayoutKeyRef + 'a) {
        self
    }
}

#[cfg(test)]
impl TextLayoutCacheKey {
    /// Quantizes layout box dimensions at 1/4 DIP (`TEXT_LAYOUT_QUANT_SCALE`).
    /// Returns `None` if dimensions are non-finite/non-positive or if `text` exceeds
    /// `TEXT_LAYOUT_MAX_CACHED_CHARS`.
    pub fn from_parts(
        format: TextFormatId,
        max_width: f32,
        max_height: f32,
        text: &str,
    ) -> Option<Self> {
        let (max_width_q, max_height_q) = quantize_cacheable_box(max_width, max_height, text)?;
        Some(Self {
            format,
            max_width_q,
            max_height_q,
            text: text.to_owned(),
        })
    }

    pub fn quantized_width(&self) -> f32 {
        dequantize_text_dim(self.max_width_q)
    }

    pub fn quantized_height(&self) -> f32 {
        dequantize_text_dim(self.max_height_q)
    }
}

fn is_cacheable_text(text: &str) -> bool {
    if text.len() <= TEXT_LAYOUT_MAX_CACHED_CHARS {
        return true;
    }
    text.chars().count() <= TEXT_LAYOUT_MAX_CACHED_CHARS
}

fn quantize_cacheable_box(max_width: f32, max_height: f32, text: &str) -> Option<(i32, i32)> {
    if !max_width.is_finite()
        || !max_height.is_finite()
        || max_width <= 0.0
        || max_height <= 0.0
        || !is_cacheable_text(text)
    {
        return None;
    }
    Some((quantize_text_dim(max_width), quantize_text_dim(max_height)))
}

/// Hit/miss/bypass/eviction counters for `BoundedTextLayoutCache`.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct TextCacheStats {
    pub hits: u64,
    pub misses: u64,
    pub bypasses: u64,
    pub evictions: u64,
}

#[cfg(test)]
impl TextCacheStats {
    pub fn total_lookups(&self) -> u64 {
        self.hits + self.misses + self.bypasses
    }

    pub fn hit_rate(&self) -> f64 {
        let total = self.total_lookups();
        if total == 0 {
            0.0
        } else {
            self.hits as f64 / total as f64
        }
    }
}

/// Single-threaded bounded LRU cache for DirectWrite text layouts + metrics.
///
/// Cache hits perform zero heap allocations and borrow the cached entry in-place without
/// cloning COM pointers. Strings longer than `TEXT_LAYOUT_MAX_CACHED_CHARS` bypass the
/// cache so large dynamic previews never evict hot UI entries.
pub struct BoundedTextLayoutCache<T> {
    capacity: usize,
    tick: u64,
    entries: HashMap<TextLayoutCacheKey, CacheEntry<T>>,
    stats: TextCacheStats,
}

impl<T> BoundedTextLayoutCache<T> {
    pub fn new(capacity: usize) -> Self {
        let cap = capacity.max(1);
        Self {
            capacity: cap,
            tick: 0,
            entries: HashMap::with_capacity(cap),
            stats: TextCacheStats::default(),
        }
    }

    /// Looks up `(format, quantized(max_width), quantized(max_height), text)` without
    /// allocating on hit. On miss, builds the layout with the quantized box dimensions,
    /// inserts into the bounded LRU map (evicting the least-recently-used entry if full),
    /// and invokes `use_val` with a shared reference to the entry.
    ///
    /// If `text` exceeds `TEXT_LAYOUT_MAX_CACHED_CHARS` or dimensions are not cacheable,
    /// invokes `build(max_width, max_height)` transiently without touching the LRU table.
    pub fn with_or_try_insert<E, R, FBuild, FUse>(
        &mut self,
        format: TextFormatId,
        max_width: f32,
        max_height: f32,
        text: &str,
        build: FBuild,
        use_val: FUse,
    ) -> Result<R, E>
    where
        FBuild: FnOnce(f32, f32) -> Result<T, E>,
        FUse: FnOnce(&T) -> R,
    {
        let Some((max_width_q, max_height_q)) = quantize_cacheable_box(max_width, max_height, text)
        else {
            self.stats.bypasses = self.stats.bypasses.saturating_add(1);
            let transient = build(max_width, max_height)?;
            return Ok(use_val(&transient));
        };

        self.tick = self.tick.wrapping_add(1);
        let now = self.tick;

        let lookup = TextLayoutLookupKey {
            format,
            max_width_q,
            max_height_q,
            text,
        };
        if let Some(entry) = self.entries.get_mut(&lookup as &dyn TextLayoutKeyRef) {
            entry.last_used = now;
            self.stats.hits = self.stats.hits.saturating_add(1);
            return Ok(use_val(&entry.value));
        }

        let layout_w = dequantize_text_dim(max_width_q);
        let layout_h = dequantize_text_dim(max_height_q);
        let value = build(layout_w, layout_h)?;
        self.stats.misses = self.stats.misses.saturating_add(1);

        if self.entries.len() >= self.capacity
            && let Some((evict_key, _)) = self.entries.iter().min_by_key(|(_, e)| e.last_used)
        {
            let evict_key = evict_key.clone();
            self.entries.remove(&evict_key);
            self.stats.evictions = self.stats.evictions.saturating_add(1);
        }

        let result = use_val(&value);
        let owned_key = TextLayoutCacheKey {
            format,
            max_width_q,
            max_height_q,
            text: text.to_owned(),
        };
        self.entries.insert(
            owned_key,
            CacheEntry {
                value,
                last_used: now,
            },
        );
        Ok(result)
    }

    pub fn clear(&mut self) {
        self.entries.clear();
        self.tick = 0;
    }

    #[cfg(test)]
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    #[cfg(test)]
    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    #[cfg(test)]
    pub fn stats(&self) -> TextCacheStats {
        self.stats
    }
}

/// Precomputed advance widths (DIP) for rolling clock characters `'0'..='9'` and `':'`
/// measured under `TextFormats::title`, avoiding per-frame `measure_text` calls during
/// 120–240Hz rolling clock animations.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ClockGlyphWidths {
    pub digits: [f32; 10],
    pub colon: f32,
}

impl ClockGlyphWidths {
    /// Builds the lookup table by measuring `'0'..='9'` and `':'` once.
    pub fn from_measured<F>(mut measure: F) -> Self
    where
        F: FnMut(char) -> f32,
    {
        let mut digits = [CLOCK_DIGIT_MIN_ADVANCE; 10];
        for (i, slot) in digits.iter_mut().enumerate() {
            let ch = (b'0' + i as u8) as char;
            let raw = measure(ch);
            *slot = if raw.is_finite() {
                raw.max(CLOCK_DIGIT_MIN_ADVANCE)
            } else {
                CLOCK_DIGIT_MIN_ADVANCE
            };
        }
        let raw_colon = measure(':');
        let colon = if raw_colon.is_finite() {
            raw_colon.max(CLOCK_COLON_MIN_ADVANCE)
        } else {
            CLOCK_COLON_MIN_ADVANCE
        };
        Self { digits, colon }
    }

    /// Returns the precomputed rolling-clock advance width (DIP) for `'0'..='9'` or `':'`,
    /// or `None` for any other character (signaling caller to fall back to `measure_text`).
    #[inline]
    pub fn advance_for(&self, ch: char) -> Option<f32> {
        match ch {
            '0'..='9' => Some(self.digits[(ch as u8 - b'0') as usize]),
            ':' => Some(self.colon),
            _ => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::compute_aspect_fit_rect;

    #[test]
    fn squircle_key_quantizes_and_clamps_radius() {
        let r1 = RectF64::from_xywh(10.0, 20.0, 420.0, 148.0);
        // Different origin, identical dimensions + sub-quantization noise -> same key.
        let r2 = RectF64::from_xywh(180.0, 14.0, 420.01, 147.99);
        let k1 = SquircleCacheKey::from_rect_radius(r1, 34.0).unwrap();
        let k2 = SquircleCacheKey::from_rect_radius(r2, 34.01).unwrap();
        assert_eq!(k1, k2);

        // Radius exceeding half-min-dimension clamps identically.
        let circle = RectF64::from_xywh(0.0, 0.0, 40.0, 40.0);
        assert_eq!(
            SquircleCacheKey::from_rect_radius(circle, 20.0),
            SquircleCacheKey::from_rect_radius(circle, 99.0)
        );

        // Zero or non-finite dimensions produce None.
        assert!(
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 0.0, 40.0), 10.0)
                .is_none()
        );
        assert!(
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, f64::NAN, 40.0), 10.0)
                .is_none()
        );
    }

    #[test]
    fn bounded_geometry_cache_reuses_steady_state_and_evicts_lru() {
        let mut cache: BoundedGeometryCache<usize> = BoundedGeometryCache::new(4);
        let mut builds = 0usize;

        let body =
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 420.0, 148.0), 34.0)
                .unwrap();
        let split =
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 38.0, 38.0), 19.0)
                .unwrap();
        let shadow =
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 302.0, 46.0), 21.0)
                .unwrap();
        let shell =
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 300.0, 44.0), 20.0)
                .unwrap();

        // Warm up all 4 steady-state shapes.
        for key in [body, split, shadow, shell] {
            let _: Result<usize, ()> = cache.get_or_try_insert(key, || {
                builds += 1;
                Ok(builds)
            });
        }
        assert_eq!(builds, 4);
        assert_eq!(cache.len(), 4);

        // 100 steady-state frames must allocate zero new geometries.
        for _ in 0..100 {
            for key in [body, split, shadow, shell] {
                let _: Result<usize, ()> = cache.get_or_try_insert(key, || {
                    builds += 1;
                    Ok(builds)
                });
            }
        }
        assert_eq!(builds, 4);

        // Touch body, shadow, shell so `split` becomes least-recently used.
        for key in [body, shadow, shell] {
            let _: Result<usize, ()> = cache.get_or_try_insert(key, || {
                builds += 1;
                Ok(builds)
            });
        }

        // Insert a new morph frame size -> evicts `split`, keeping cache bounded at capacity 4.
        let morph =
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 350.0, 110.0), 28.0)
                .unwrap();
        let _: Result<usize, ()> = cache.get_or_try_insert(morph, || {
            builds += 1;
            Ok(builds)
        });
        assert_eq!(cache.len(), 4);
        assert_eq!(builds, 5);

        // `body` is still cached (0 new builds); `split` was evicted (triggers rebuild).
        let _: Result<usize, ()> = cache.get_or_try_insert(body, || {
            builds += 1;
            Ok(builds)
        });
        assert_eq!(builds, 5);

        let _: Result<usize, ()> = cache.get_or_try_insert(split, || {
            builds += 1;
            Ok(builds)
        });
        assert_eq!(builds, 6);
        assert_eq!(cache.len(), 4);

        // Clear resets cache cleanly (resize / device-lost recovery).
        cache.clear();
        assert!(cache.is_empty());
    }

    #[test]
    fn cover_revision_tracker_bakes_blur_only_on_revision_change_or_invalidation() {
        let mut tracker = CoverRevisionTracker::default();

        // First upload of revision 1 uploads cover and bakes blur.
        let p1 = tracker.plan_sync(Some(1), true);
        assert_eq!(
            p1,
            CoverSyncPlan {
                upload_cover: true,
                bake_blur: true,
            }
        );
        tracker.mark_cover_uploaded(1);
        tracker.mark_blur_baked(1);

        // Subsequent frames with the same revision perform zero GPU work.
        for _ in 0..60 {
            assert_eq!(
                tracker.plan_sync(Some(1), true),
                CoverSyncPlan {
                    upload_cover: false,
                    bake_blur: false,
                }
            );
        }

        // Resize / cache invalidation re-bakes blur once without re-uploading cover.
        tracker.invalidate_blur();
        assert_eq!(
            tracker.plan_sync(Some(1), true),
            CoverSyncPlan {
                upload_cover: false,
                bake_blur: true,
            }
        );
        tracker.mark_blur_baked(1);
        assert_eq!(
            tracker.plan_sync(Some(1), true),
            CoverSyncPlan {
                upload_cover: false,
                bake_blur: false,
            }
        );

        // New cover revision triggers both upload and blur bake.
        assert_eq!(
            tracker.plan_sync(Some(2), true),
            CoverSyncPlan {
                upload_cover: true,
                bake_blur: true,
            }
        );
        tracker.mark_cover_uploaded(2);
        // If blur effect is unavailable, no blur pass is scheduled.
        assert_eq!(
            tracker.plan_sync(Some(2), false),
            CoverSyncPlan {
                upload_cover: false,
                bake_blur: false,
            }
        );

        // Clearing cover resets state so rev 2 re-uploads if it returns.
        tracker.clear_all();
        assert_eq!(
            tracker.plan_sync(Some(2), true),
            CoverSyncPlan {
                upload_cover: true,
                bake_blur: true,
            }
        );
    }

    #[test]
    fn bitmap_brush_transform_maps_aspect_fit_corners_for_all_ratios() {
        let container = RectF64::from_xywh(22.0, 22.0, 140.0, 100.0);

        for (src_w, src_h) in [(1600, 900), (300, 600), (96, 96), (3840, 2160)] {
            let fit = compute_aspect_fit_rect(container, src_w, src_h);
            let xf = compute_bitmap_brush_transform(fit, src_w, src_h);
            let (x0, y0) = xf.apply(0.0, 0.0);
            let (x1, y1) = xf.apply(src_w as f32, src_h as f32);
            assert!((x0 - fit.left as f32).abs() < 1e-3);
            assert!((y0 - fit.top as f32).abs() < 1e-3);
            assert!((x1 - fit.right as f32).abs() < 1e-3);
            assert!((y1 - fit.bottom as f32).abs() < 1e-3);
        }

        // High-res image into tiny pill thumbnail must not be clamped at 0.01 scale.
        let pill_box = RectF64::from_xywh(12.0, 6.0, 34.0, 24.0);
        let fit = compute_aspect_fit_rect(pill_box, 3840, 2160);
        let xf = compute_bitmap_brush_transform(fit, 3840, 2160);
        let (x1, y1) = xf.apply(3840.0, 2160.0);
        assert!((x1 - fit.right as f32).abs() < 1e-3);
        assert!((y1 - fit.bottom as f32).abs() < 1e-3);
    }

    #[test]
    fn text_layout_key_quantizes_at_quarter_dip_and_separates_formats() {
        let k1 = TextLayoutCacheKey::from_parts(TextFormatId::Title, 180.0, 24.0, "Hello").unwrap();
        // Sub-quarter-DIP jitter (±0.10 DIP) must coalesce to the exact same key.
        let k2 =
            TextLayoutCacheKey::from_parts(TextFormatId::Title, 180.09, 23.92, "Hello").unwrap();
        assert_eq!(k1, k2);
        assert!((k1.quantized_width() - 180.0).abs() < 1e-6);
        assert!((k1.quantized_height() - 24.0).abs() < 1e-6);

        // Step >= 0.25 DIP produces a distinct quantized key.
        let k3 =
            TextLayoutCacheKey::from_parts(TextFormatId::Title, 180.25, 24.0, "Hello").unwrap();
        assert_ne!(k1, k3);

        // Different format IDs with identical text & box do not collide.
        let k_sub =
            TextLayoutCacheKey::from_parts(TextFormatId::Subtitle, 180.0, 24.0, "Hello").unwrap();
        assert_ne!(k1, k_sub);

        // Zero, negative, or non-finite dimensions are not cacheable.
        assert!(TextLayoutCacheKey::from_parts(TextFormatId::Title, 0.0, 24.0, "Hi").is_none());
        assert!(TextLayoutCacheKey::from_parts(TextFormatId::Title, 100.0, -1.0, "Hi").is_none());
        assert!(
            TextLayoutCacheKey::from_parts(TextFormatId::Title, f32::NAN, 24.0, "Hi").is_none()
        );
        assert!(
            TextLayoutCacheKey::from_parts(TextFormatId::Title, f32::INFINITY, 24.0, "Hi")
                .is_none()
        );
    }

    #[test]
    fn text_layout_cache_hits_steady_state_and_evicts_lru_at_capacity() {
        let mut cache: BoundedTextLayoutCache<usize> = BoundedTextLayoutCache::new(4);
        let mut builds = 0usize;

        let items = [
            (TextFormatId::Title, 160.0, 24.0, "Now Playing"),
            (TextFormatId::Subtitle, 160.0, 18.0, "Artist Name"),
            (TextFormatId::Glyph, 24.0, 24.0, "\u{E768}"),
            (TextFormatId::Caption, 48.0, 16.0, "02:34"),
        ];

        // Warm-up pass: 4 misses, 4 builds.
        for (fmt, w, h, s) in items {
            let id: usize = cache
                .with_or_try_insert(
                    fmt,
                    w,
                    h,
                    s,
                    |_, _| -> Result<usize, ()> {
                        builds += 1;
                        Ok(builds)
                    },
                    |&v| v,
                )
                .unwrap();
            assert_eq!(id, builds);
        }
        assert_eq!(builds, 4);
        assert_eq!(cache.len(), 4);

        // 1,000 steady-state frames (simulating 25Hz spectrum repaints) with minor sub-quarter-DIP
        // jitter: zero additional builds and > 99% cache hit rate.
        for frame in 0..1_000usize {
            let jitter = if frame % 2 == 0 { 0.05 } else { -0.05 };
            for (fmt, w, h, s) in items {
                cache
                    .with_or_try_insert(
                        fmt,
                        w + jitter,
                        h,
                        s,
                        |_, _| -> Result<usize, ()> {
                            builds += 1;
                            Ok(builds)
                        },
                        |_| (),
                    )
                    .unwrap();
            }
        }
        assert_eq!(builds, 4);
        assert!(cache.stats().hit_rate() > 0.99);

        // Touch items 0, 2, 3 so item 1 ("Artist Name") is least-recently used.
        for idx in [0, 2, 3] {
            let (fmt, w, h, s) = items[idx];
            cache
                .with_or_try_insert(
                    fmt,
                    w,
                    h,
                    s,
                    |_, _| -> Result<usize, ()> {
                        builds += 1;
                        Ok(builds)
                    },
                    |_| (),
                )
                .unwrap();
        }
        assert_eq!(builds, 4);

        // Inserting a 5th unique entry must evict item 1 while staying strictly at capacity 4.
        cache
            .with_or_try_insert(
                TextFormatId::Badge,
                54.0,
                22.0,
                "1/4",
                |_, _| -> Result<usize, ()> {
                    builds += 1;
                    Ok(builds)
                },
                |_| (),
            )
            .unwrap();
        assert_eq!(cache.len(), 4);
        assert_eq!(builds, 5);
        assert_eq!(cache.stats().evictions, 1);

        // Item 0 is still hot (0 builds), while evicted item 1 triggers a rebuild.
        let (fmt0, w0, h0, s0) = items[0];
        cache
            .with_or_try_insert(
                fmt0,
                w0,
                h0,
                s0,
                |_, _| -> Result<usize, ()> {
                    builds += 1;
                    Ok(builds)
                },
                |_| (),
            )
            .unwrap();
        assert_eq!(builds, 5);

        let (fmt1, w1, h1, s1) = items[1];
        cache
            .with_or_try_insert(
                fmt1,
                w1,
                h1,
                s1,
                |_, _| -> Result<usize, ()> {
                    builds += 1;
                    Ok(builds)
                },
                |_| (),
            )
            .unwrap();
        assert_eq!(builds, 6);
        assert_eq!(cache.len(), 4);
    }

    #[test]
    fn text_layout_cache_bypasses_overlong_strings_without_evicting_hot_entries() {
        let mut cache: BoundedTextLayoutCache<usize> = BoundedTextLayoutCache::new(2);
        let mut builds = 0usize;

        for label in ["Hot A", "Hot B"] {
            cache
                .with_or_try_insert(
                    TextFormatId::Title,
                    200.0,
                    24.0,
                    label,
                    |_, _| -> Result<usize, ()> {
                        builds += 1;
                        Ok(builds)
                    },
                    |_| (),
                )
                .unwrap();
        }
        assert_eq!(cache.len(), 2);
        assert_eq!(builds, 2);

        // Exactly at the threshold (256 Unicode chars) is still cacheable.
        let exact_limit: String = "中".repeat(TEXT_LAYOUT_MAX_CACHED_CHARS);
        assert!(
            TextLayoutCacheKey::from_parts(TextFormatId::Subtitle, 300.0, 20.0, &exact_limit)
                .is_some()
        );

        // Over the threshold (257 chars, e.g. large clipboard preview) must bypass the cache
        // without evicting "Hot A" or "Hot B".
        let huge_clipboard: String = "x".repeat(TEXT_LAYOUT_MAX_CACHED_CHARS + 1);
        let huge_cjk: String = "字".repeat(TEXT_LAYOUT_MAX_CACHED_CHARS + 1);
        for long_text in [&huge_clipboard, &huge_cjk] {
            let built_val: usize = cache
                .with_or_try_insert(
                    TextFormatId::Subtitle,
                    320.0,
                    24.0,
                    long_text,
                    |w, h| -> Result<usize, ()> {
                        assert!((w - 320.0).abs() < 1e-6);
                        assert!((h - 24.0).abs() < 1e-6);
                        builds += 1;
                        Ok(builds)
                    },
                    |&v| v,
                )
                .unwrap();
            assert_eq!(built_val, builds);
        }
        assert_eq!(cache.len(), 2);
        assert_eq!(cache.stats().bypasses, 2);
        assert_eq!(cache.stats().evictions, 0);

        // Both hot entries must still hit without rebuilding.
        let builds_before = builds;
        for label in ["Hot A", "Hot B"] {
            cache
                .with_or_try_insert(
                    TextFormatId::Title,
                    200.0,
                    24.0,
                    label,
                    |_, _| -> Result<usize, ()> {
                        builds += 1;
                        Ok(builds)
                    },
                    |_| (),
                )
                .unwrap();
        }
        assert_eq!(builds, builds_before);
    }

    #[test]
    fn text_layout_cache_clear_invalidates_on_dpi_or_device_lost() {
        let mut cache: BoundedTextLayoutCache<u32> = BoundedTextLayoutCache::new(16);
        let mut dpi_generation = 1u32;

        let v1 = cache
            .with_or_try_insert(
                TextFormatId::Title,
                140.0,
                22.0,
                "12:34",
                |_, _| -> Result<u32, ()> { Ok(dpi_generation) },
                |&v| v,
            )
            .unwrap();
        assert_eq!(v1, 1);
        assert_eq!(cache.len(), 1);

        // Simulate DPI change (100% -> 150%) or D2DERR_RECREATE_TARGET.
        dpi_generation = 2;
        cache.clear();
        assert!(cache.is_empty());

        let v2 = cache
            .with_or_try_insert(
                TextFormatId::Title,
                140.0,
                22.0,
                "12:34",
                |_, _| -> Result<u32, ()> { Ok(dpi_generation) },
                |&v| v,
            )
            .unwrap();
        assert_eq!(v2, 2);
    }

    #[test]
    fn clock_glyph_widths_precomputes_digits_and_colon_with_floors() {
        let mut measured = Vec::new();
        let widths = ClockGlyphWidths::from_measured(|ch| {
            measured.push(ch);
            match ch {
                '1' => 6.0,      // below 8.0 floor -> clamps to 8.0
                ':' => 3.2,      // below 4.5 floor -> clamps to 4.5
                '8' => 9.5,      // above floor -> preserved
                '9' => f32::NAN, // non-finite -> safe floor fallback
                _ => 8.5,
            }
        });

        assert_eq!(measured.len(), 11);
        assert_eq!(widths.advance_for('1'), Some(CLOCK_DIGIT_MIN_ADVANCE));
        assert_eq!(widths.advance_for(':'), Some(CLOCK_COLON_MIN_ADVANCE));
        assert_eq!(widths.advance_for('8'), Some(9.5));
        assert_eq!(widths.advance_for('9'), Some(CLOCK_DIGIT_MIN_ADVANCE));
        assert_eq!(widths.advance_for('0'), Some(8.5));
        // Non-clock characters return None so callers fall back to DirectWrite measurement.
        assert_eq!(widths.advance_for('A'), None);
        assert_eq!(widths.advance_for(' '), None);
    }

    #[test]
    fn rolling_clock_240fps_and_25hz_spectrum_hit_rate_exceeds_98_percent() {
        let mut cache: BoundedTextLayoutCache<usize> =
            BoundedTextLayoutCache::new(TEXT_LAYOUT_CACHE_CAPACITY);
        let mut create_calls = 0usize;

        // Precompute clock glyph widths once (11 calls) instead of per-frame measure_text.
        let clock_widths = ClockGlyphWidths::from_measured(|ch| {
            create_calls += 1;
            if ch == ':' { 4.5 } else { 8.5 }
        });
        assert_eq!(create_calls, 11);

        // Simulate 1,000 frames of 240fps rolling clock + 25Hz media spectrum expanded card.
        // Without cache: 1,000 frames * ~12 text draws/measurements = ~12,000 CreateTextLayout calls.
        let clock_chars = ['1', '2', ':', '3', '4'];
        let expanded_texts = [
            (TextFormatId::Title, 240.0, 22.0, "Midnight City"),
            (
                TextFormatId::Subtitle,
                240.0,
                18.0,
                "M83 — Hurry Up, We're Dreaming",
            ),
            (TextFormatId::Caption, 48.0, 16.0, "04:03"),
            (TextFormatId::Glyph, 28.0, 28.0, "\u{E892}"),
            (TextFormatId::Glyph, 32.0, 28.0, "\u{E769}"),
            (TextFormatId::Glyph, 28.0, 28.0, "\u{E893}"),
            (TextFormatId::CaptionLeft, 120.0, 20.0, "Speakers (Realtek)"),
        ];

        let mut buf = [0u8; 4];
        for _ in 0..1_000 {
            // Clock pill: widths come from precomputed table (0 CreateTextLayout calls);
            // glyph draws hit the text layout cache.
            for ch in clock_chars {
                let adv = clock_widths.advance_for(ch).unwrap();
                let s = ch.encode_utf8(&mut buf);
                cache
                    .with_or_try_insert(
                        TextFormatId::Title,
                        adv + 4.0,
                        36.0,
                        s,
                        |_, _| -> Result<usize, ()> {
                            create_calls += 1;
                            Ok(create_calls)
                        },
                        |_| (),
                    )
                    .unwrap();
            }
            // Subtitle measurement + draw.
            cache
                .with_or_try_insert(
                    TextFormatId::Subtitle,
                    TEXT_MEASURE_MAX_WIDTH,
                    TEXT_MEASURE_MAX_HEIGHT,
                    "Tue 29 Dec",
                    |_, _| -> Result<usize, ()> {
                        create_calls += 1;
                        Ok(create_calls)
                    },
                    |_| (),
                )
                .unwrap();
            for (fmt, w, h, s) in expanded_texts {
                cache
                    .with_or_try_insert(
                        fmt,
                        w,
                        h,
                        s,
                        |_, _| -> Result<usize, ()> {
                            create_calls += 1;
                            Ok(create_calls)
                        },
                        |_| (),
                    )
                    .unwrap();
            }
        }

        // Only 11 precompute calls + 13 unique layouts = 24 total vs 13,000+ uncached (>99.8% reduction).
        assert_eq!(create_calls, 11 + 5 + 1 + expanded_texts.len());
        assert!(cache.stats().hit_rate() >= 0.99);
    }

    #[test]
    fn bitmap_brush_transform_maps_fly_in_inner_card_across_flight_frames() {
        // Simulate screenshot fly-in card shrinking from capture size down to island entry.
        let src_w = 1920u32;
        let src_h = 1080u32;
        for (left, top, card_w, card_h) in [
            (320.0_f64, 180.0_f64, 640.0_f64, 360.0_f64),
            (510.0, 92.0, 220.0, 124.0),
            (600.0, 16.0, 32.0, 20.0),
            (610.0, 12.0, 6.0, 6.0),
        ] {
            let inner = RectF64::from_xywh(
                left + 2.0,
                top + 2.0,
                (card_w - 4.0).max(4.0),
                (card_h - 4.0).max(4.0),
            );
            let xf = compute_bitmap_brush_transform(inner, src_w, src_h);
            let (x0, y0) = xf.apply(0.0, 0.0);
            let (x1, y1) = xf.apply(src_w as f32, src_h as f32);
            assert!((x0 - inner.left as f32).abs() < 1e-3);
            assert!((y0 - inner.top as f32).abs() < 1e-3);
            assert!((x1 - inner.right as f32).abs() < 1e-3);
            assert!((y1 - inner.bottom as f32).abs() < 1e-3);
        }

        // Degenerate zero source dimensions must stay finite and positive-scaled.
        let inner = RectF64::from_xywh(10.0, 20.0, 40.0, 24.0);
        let xf = compute_bitmap_brush_transform(inner, 0, 0);
        assert!(xf.scale_x.is_finite() && xf.scale_x > 0.0);
        assert!(xf.scale_y.is_finite() && xf.scale_y > 0.0);
        assert_eq!(xf.apply(0.0, 0.0), (10.0, 20.0));
    }

    fn steady_pill_clock_frame() -> IslandFrameState {
        use dland_core::activity::ActivitySet;
        use dland_core::annotation::Rgba;
        use dland_core::rolling_clock::RollingChar;

        IslandFrameState {
            body_rect: RectF64::from_xywh(340.0, 8.0, 200.0, 40.0),
            corner_radius: 20.0,
            split_rect: None,
            split_scale: 0.0,
            hovered_split: false,
            toolbar: None,
            rolling_clock_chars: "12:34"
                .chars()
                .map(|c| RollingChar {
                    prev: c,
                    next: c,
                    progress: 1.0,
                })
                .collect(),
            expanded_clock: None,
            screenshot_thumbnail: None,
            screenshot_gallery_view: None,
            privacy_dots: crate::PrivacyDotsView::default(),
            media_view: None,
            show_expanded_media: false,
            shelf_view: None,
            weather_view: None,
            power_view: None,
            system_monitor_view: None,
            agy_view: None,
            palette: crate::ThemePalette::DARK,
            activities: ActivitySet::default(),
            expanded: false,
            expand_progress: 0.0,
            dot_mode: false,
            content_opacity: 1.0,
            absorption_pulse: 0.0,
            absorption_color: Rgba::rgb(0x10, 0xAE, 0xFF),
            drop_hover_glow: 0.0,
            drop_hover_label: String::new(),
            morph_energy: 0.0,
            dpi_scale: 1.0,
        }
    }

    #[test]
    fn needs_island_geometric_mask_covers_steady_and_overflow_branches() {
        use dland_core::annotation::Rgba;
        use dland_core::rolling_clock::RollingChar;

        // 1. Steady-state clock pill: must skip PushLayer.
        let base = steady_pill_clock_frame();
        assert!(!needs_island_geometric_mask(&base, false));

        // 2. Rolling clock digit mid-animation: must enable PushLayer to clip vertical slide.
        let mut rolling = base.clone();
        rolling.rolling_clock_chars[4] = RollingChar {
            prev: '4',
            next: '5',
            progress: 0.45,
        };
        assert!(needs_island_geometric_mask(&rolling, false));

        // 3. Morphing transitions: morph_energy > 0.01 or intermediate expand_progress -> true.
        let mut morphing_energy = base.clone();
        morphing_energy.morph_energy = 0.25;
        assert!(needs_island_geometric_mask(&morphing_energy, false));

        let mut mid_expand = base.clone();
        mid_expand.expanded = true;
        mid_expand.expand_progress = 0.5;
        assert!(needs_island_geometric_mask(&mid_expand, false));

        let mut mid_collapse = base.clone();
        mid_collapse.expanded = false;
        mid_collapse.expand_progress = 0.3;
        assert!(needs_island_geometric_mask(&mid_collapse, false));

        // 4. Absorption radial bloom and drag-hover overlay -> true.
        let mut absorbing = base.clone();
        absorbing.absorption_pulse = 0.4;
        assert!(needs_island_geometric_mask(&absorbing, false));

        let mut drop_hover = base.clone();
        drop_hover.drop_hover_glow = 0.5;
        assert!(needs_island_geometric_mask(&drop_hover, false));

        // 5. Expanded steady-state non-overflowing panels (Clock, Weather, Power) -> false.
        let mut expanded_clock = base.clone();
        expanded_clock.expanded = true;
        expanded_clock.expand_progress = 1.0;
        expanded_clock.body_rect = RectF64::from_xywh(230.0, 8.0, 420.0, 140.0);
        expanded_clock.corner_radius = 26.0;
        expanded_clock.expanded_clock = Some(crate::ExpandedClockView {
            time_hms: "12:34:56".into(),
            date_text: "Tue 29 Dec".into(),
            utc_offset: "UTC+8".into(),
            zone_name: "Asia/Shanghai".into(),
        });
        assert!(!needs_island_geometric_mask(&expanded_clock, false));

        // 6. Expanded Media with blurred cover or album cover art -> true; without cover -> false.
        let mut expanded_media = expanded_clock.clone();
        expanded_media.expanded_clock = None;
        expanded_media.show_expanded_media = true;
        expanded_media.media_view = Some(crate::MediaRenderView {
            title: "Track".into(),
            artist: "Artist".into(),
            lyric: None,
            lyric_sub: None,
            is_playing: true,
            progress: Some(0.5),
            position_label: "01:30".into(),
            duration_label: "03:00".into(),
            accent: Rgba::rgb(0x10, 0xAE, 0xFF),
            spectrum_bars: [0.2; 8],
            output_device_name: None,
            cover: None,
        });
        assert!(!needs_island_geometric_mask(&expanded_media, false));
        assert!(needs_island_geometric_mask(&expanded_media, true));

        if let Some(mv) = expanded_media.media_view.as_mut() {
            mv.cover = Some(crate::ThumbnailPreview {
                revision: 1,
                width: 64,
                height: 64,
                bgra: std::sync::Arc::from(vec![0u8; 64 * 64 * 4]),
            });
        }
        assert!(needs_island_geometric_mask(&expanded_media, false));

        // 7. Expanded scrollable / clipped card panels (Screenshot Gallery & Shelf) -> true.
        let mut expanded_gallery = expanded_clock.clone();
        expanded_gallery.expanded_clock = None;
        expanded_gallery.screenshot_gallery_view = Some(crate::ScreenshotGalleryView {
            title: "Screenshots".into(),
            empty_hint: String::new(),
            clear_label: "Clear".into(),
            page_index: 0,
            page_count: 2,
            items: Vec::new(),
        });
        assert!(needs_island_geometric_mask(&expanded_gallery, false));

        let mut expanded_shelf = expanded_clock.clone();
        expanded_shelf.expanded_clock = None;
        expanded_shelf.shelf_view = Some(crate::ShelfRenderView {
            is_files: false,
            title: "Clipboard".into(),
            empty_hint: String::new(),
            clear_label: "Clear".into(),
            page_index: 0,
            page_count: 2,
            items: Vec::new(),
        });
        assert!(needs_island_geometric_mask(&expanded_shelf, false));

        // 8. Tiny transitional body or non-finite values conservatively fall back to true.
        let mut tiny = base.clone();
        tiny.body_rect = RectF64::from_xywh(400.0, 8.0, 40.0, 20.0);
        assert!(needs_island_geometric_mask(&tiny, false));

        let mut nan_state = base;
        nan_state.morph_energy = f64::NAN;
        assert!(needs_island_geometric_mask(&nan_state, false));
    }

    #[test]
    fn resize_cache_lifecycle_preserves_caches_on_size_change_invalidates_text_on_dpi_and_clears_all_on_device_lost()
     {
        use crate::backend_rules::{
            HR_DXGI_ERROR_DEVICE_REMOVED, map_dxgi_error, plan_resize, should_clear_caches_on_error,
        };

        let mut squircle_cache: BoundedGeometryCache<usize> =
            BoundedGeometryCache::new(SQUIRCLE_CACHE_CAPACITY);
        let mut text_layout_cache: BoundedTextLayoutCache<usize> =
            BoundedTextLayoutCache::new(TEXT_LAYOUT_CACHE_CAPACITY);
        let mut cover_tracker = CoverRevisionTracker::default();

        let mut squircle_builds = 0usize;
        let mut text_builds = 0usize;
        let mut clock_measure_calls = 0usize;

        let body_key =
            SquircleCacheKey::from_rect_radius(RectF64::from_xywh(0.0, 0.0, 420.0, 148.0), 34.0)
                .unwrap();
        let _: Result<usize, ()> = squircle_cache.get_or_try_insert(body_key, || {
            squircle_builds += 1;
            Ok(squircle_builds)
        });
        let _: Result<usize, ()> = text_layout_cache.with_or_try_insert(
            TextFormatId::Title,
            240.0,
            24.0,
            "12:34",
            |_, _| {
                text_builds += 1;
                Ok(text_builds)
            },
            |&v| v,
        );
        let mut clock_widths = ClockGlyphWidths::from_measured(|ch| {
            clock_measure_calls += 1;
            if ch == ':' { 5.0 } else { 9.0 }
        });
        cover_tracker.mark_cover_uploaded(1);
        cover_tracker.mark_blur_baked(1);
        assert_eq!(squircle_builds, 1);
        assert_eq!(text_builds, 1);
        assert_eq!(clock_measure_calls, 11);

        // Helper applying the same cache invalidation policy as `DCompRenderer::resize`.
        let apply_resize_policy = |policy: crate::backend_rules::ResizeCachePolicy,
                                   squircle: &mut BoundedGeometryCache<usize>,
                                   text: &mut BoundedTextLayoutCache<usize>,
                                   cover: &mut CoverRevisionTracker,
                                   clock: &mut ClockGlyphWidths,
                                   clock_calls: &mut usize| {
            if policy.clear_gpu_caches {
                squircle.clear();
                text.clear();
                cover.invalidate_blur();
                *clock = ClockGlyphWidths::from_measured(|ch| {
                    *clock_calls += 1;
                    if ch == ':' { 5.0 } else { 9.0 }
                });
            }
            if policy.clear_text_layout_cache {
                text.clear();
            }
            if policy.recompute_clock_widths {
                *clock = ClockGlyphWidths::from_measured(|ch| {
                    *clock_calls += 1;
                    if ch == ':' { 5.0 } else { 9.0 }
                });
            }
        };

        // 1. Pure size change (e.g. toggling toolbar height at same 96 DPI):
        //    all GPU caches, text layouts, clock widths, and blurred cover state stay warm.
        let size_plan = plan_resize(420, 168, 96.0, 420, 222, 96.0).expect("height changed");
        apply_resize_policy(
            size_plan.cache_policy(),
            &mut squircle_cache,
            &mut text_layout_cache,
            &mut cover_tracker,
            &mut clock_widths,
            &mut clock_measure_calls,
        );
        let _: Result<usize, ()> = squircle_cache.get_or_try_insert(body_key, || {
            squircle_builds += 1;
            Ok(squircle_builds)
        });
        let _: Result<usize, ()> = text_layout_cache.with_or_try_insert(
            TextFormatId::Title,
            240.0,
            24.0,
            "12:34",
            |_, _| {
                text_builds += 1;
                Ok(text_builds)
            },
            |&v| v,
        );
        assert_eq!(squircle_builds, 1, "pure resize must not rebuild squircles");
        assert_eq!(text_builds, 1, "pure resize must not rebuild text layouts");
        assert_eq!(
            clock_measure_calls, 11,
            "pure resize must not recompute clock glyph widths"
        );
        assert_eq!(
            cover_tracker.plan_sync(Some(1), true),
            CoverSyncPlan {
                upload_cover: false,
                bake_blur: false,
            },
            "pure resize must not invalidate baked blurred cover"
        );

        // 2. DPI change (e.g. moving window to 150% monitor):
        //    GPU caches & blur stay warm; text layout cache clears once and clock widths
        //    recompute exactly once (+11 measurements, never +22).
        let dpi_plan = plan_resize(420, 222, 96.0, 630, 333, 144.0).expect("dpi changed");
        apply_resize_policy(
            dpi_plan.cache_policy(),
            &mut squircle_cache,
            &mut text_layout_cache,
            &mut cover_tracker,
            &mut clock_widths,
            &mut clock_measure_calls,
        );
        assert!(text_layout_cache.is_empty());
        assert_eq!(squircle_cache.len(), 1);
        assert_eq!(
            clock_measure_calls, 22,
            "DPI change must recompute clock glyph widths exactly once"
        );
        assert_eq!(
            cover_tracker.plan_sync(Some(1), true),
            CoverSyncPlan {
                upload_cover: false,
                bake_blur: false,
            },
            "DPI change must preserve 96-DPI offscreen blurred cover"
        );
        let _: Result<usize, ()> = squircle_cache.get_or_try_insert(body_key, || {
            squircle_builds += 1;
            Ok(squircle_builds)
        });
        let _: Result<usize, ()> = text_layout_cache.with_or_try_insert(
            TextFormatId::Title,
            240.0,
            24.0,
            "12:34",
            |_, _| {
                text_builds += 1;
                Ok(text_builds)
            },
            |&v| v,
        );
        assert_eq!(squircle_builds, 1, "DPI change must preserve DIP squircles");
        assert_eq!(text_builds, 2, "DPI change must rebuild text layout once");

        // 3a. Non-DeviceLost API error preserves caches.
        let api_err = map_dxgi_error("ResizeBuffers", 0x8000_4005u32 as i32, "E_FAIL");
        assert!(!should_clear_caches_on_error(&api_err));
        assert_eq!(squircle_cache.len(), 1);
        assert_eq!(text_layout_cache.len(), 1);

        // 3b. DeviceLost error still performs full cache invalidation.
        let lost_err = map_dxgi_error("ResizeBuffers", HR_DXGI_ERROR_DEVICE_REMOVED, "removed");
        assert!(should_clear_caches_on_error(&lost_err));
        if should_clear_caches_on_error(&lost_err) {
            squircle_cache.clear();
            text_layout_cache.clear();
            cover_tracker.invalidate_blur();
            clock_widths = ClockGlyphWidths::from_measured(|ch| {
                clock_measure_calls += 1;
                if ch == ':' { 5.0 } else { 9.0 }
            });
        }
        assert!(squircle_cache.is_empty());
        assert!(text_layout_cache.is_empty());
        assert_eq!(clock_measure_calls, 33);
        assert_eq!(clock_widths.advance_for(':'), Some(5.0));
        assert_eq!(
            cover_tracker.plan_sync(Some(1), true),
            CoverSyncPlan {
                upload_cover: false,
                bake_blur: true,
            },
            "DeviceLost must invalidate blur so recovery re-bakes offscreen bitmap"
        );
    }
}
