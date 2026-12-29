//! Cross-platform caching primitives and transform helpers for `dland-render`.
//!
//! Kept free of Win32/Direct2D types so unit tests exercise quantization, bounded LRU eviction,
//! cover-revision blur invalidation, and bitmap-brush transform math on both Linux and Windows.

use std::collections::HashMap;

use dland_core::squircle::RectF64;

/// Quantization resolution for squircle cache keys: 1/16 DIP (0.0625 DIP).
/// Fine enough to be visually indistinguishable across DPI scales while collapsing
/// sub-pixel floating-point noise in steady state.
pub const SQUIRCLE_QUANT_SCALE: f64 = 16.0;

/// Maximum number of cached squircle geometries held by `DCompRenderer`.
/// Steady-state frames use at most 4 shapes (`body_rect`, `split_rect`, toolbar shadow,
/// toolbar shell); 32 slots keep recent states warm without unbounded growth during morphs.
pub const SQUIRCLE_CACHE_CAPACITY: usize = 32;

const MAX_QUANTIZABLE_DIP: f64 = 1_000_000.0;

fn quantize_dip(value: f64) -> i32 {
    let clamped = value.clamp(0.0, MAX_QUANTIZABLE_DIP);
    (clamped * SQUIRCLE_QUANT_SCALE).round() as i32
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
}
