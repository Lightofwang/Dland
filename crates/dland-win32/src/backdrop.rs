//! Reusable GDI outer-strip luminance sampler feeding `ContrastHysteresisState`.
//!
//! Strictly samples outside the island rectangle (`dland_core::contrast::compute_outer_strips`)
//! so changing the island between dark/light never triggers self-feedback flicker.

use dland_core::annotation::RectI32;
use dland_core::contrast::average_bgra_luminance;
#[cfg(windows)]
use dland_core::contrast::compute_outer_strips;
#[cfg(windows)]
use windows::Win32::Graphics::Gdi::{
    BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BitBlt, CreateCompatibleDC, CreateDIBSection,
    DIB_RGB_COLORS, DeleteDC, DeleteObject, GetDC, HBITMAP, HDC, HGDIOBJ, ReleaseDC, SRCCOPY,
    SelectObject,
};

const MAX_STRIP_W: i32 = 1600;
const MAX_STRIP_H: i32 = 256;

#[cfg_attr(not(windows), allow(dead_code))]
fn clamp_strip_dimensions(width: i32, height: i32) -> Option<(usize, usize)> {
    let w = width.clamp(0, MAX_STRIP_W);
    let h = height.clamp(0, MAX_STRIP_H);
    if w <= 0 || h <= 0 {
        None
    } else {
        Some((w as usize, h as usize))
    }
}

#[cfg_attr(not(windows), allow(dead_code))]
fn accumulate_bgra_strip_rows(
    bgra: &[u8],
    width: usize,
    height: usize,
    stride: usize,
    weighted_sum: &mut f64,
    total_weight: &mut usize,
) {
    let row_bytes = width.saturating_mul(4);
    if width == 0 || height == 0 || stride < row_bytes {
        return;
    }
    let count = width.div_ceil(2);
    for row in 0..height {
        let start = row * stride;
        let Some(row_slice) = bgra.get(start..start + row_bytes) else {
            break;
        };
        if let Some(luma) = average_bgra_luminance(row_slice, 2) {
            *weighted_sum += luma * count as f64;
            *total_weight += count;
        }
    }
}

#[cfg_attr(not(windows), allow(dead_code))]
fn finalize_weighted_luminance(weighted_sum: f64, total_weight: usize) -> Option<f64> {
    if total_weight == 0 {
        None
    } else {
        Some((weighted_sum / total_weight as f64).clamp(0.0, 1.0))
    }
}

#[cfg_attr(not(windows), allow(dead_code))]
fn sample_strips_luminance<I, F>(strips: I, mut visit_strip: F) -> Option<f64>
where
    I: IntoIterator<Item = Option<RectI32>>,
    F: FnMut(RectI32, i32, i32, &mut dyn FnMut(&[u8], usize)),
{
    let mut weighted_sum = 0.0f64;
    let mut total_weight = 0usize;

    for strip in strips.into_iter().flatten() {
        let Some((w, h)) = clamp_strip_dimensions(strip.width, strip.height) else {
            continue;
        };
        visit_strip(strip, w as i32, h as i32, &mut |bgra, stride| {
            accumulate_bgra_strip_rows(bgra, w, h, stride, &mut weighted_sum, &mut total_weight);
        });
    }

    finalize_weighted_luminance(weighted_sum, total_weight)
}

#[cfg(windows)]
pub struct BackdropSampler {
    mem_dc: HDC,
    dib: HBITMAP,
    old_obj: HGDIOBJ,
    bits: *mut u8,
    stride: usize,
}

#[cfg(windows)]
impl BackdropSampler {
    pub fn new() -> Option<Self> {
        let screen_dc = unsafe { GetDC(None) };
        if screen_dc.is_invalid() {
            return None;
        }
        let mem_dc = unsafe { CreateCompatibleDC(Some(screen_dc)) };
        if mem_dc.is_invalid() {
            unsafe { ReleaseDC(None, screen_dc) };
            return None;
        }

        let bmi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: MAX_STRIP_W,
                biHeight: -MAX_STRIP_H, // top-down
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            },
            ..Default::default()
        };

        let mut bits: *mut core::ffi::c_void = std::ptr::null_mut();
        let dib_res =
            unsafe { CreateDIBSection(Some(screen_dc), &bmi, DIB_RGB_COLORS, &mut bits, None, 0) };
        unsafe { ReleaseDC(None, screen_dc) };

        let dib = match dib_res {
            Ok(h) if !h.is_invalid() && !bits.is_null() => h,
            Ok(h) => {
                if !h.is_invalid() {
                    let _ = unsafe { DeleteObject(h.into()) };
                }
                let _ = unsafe { DeleteDC(mem_dc) };
                return None;
            }
            Err(_) => {
                let _ = unsafe { DeleteDC(mem_dc) };
                return None;
            }
        };

        let old_obj = unsafe { SelectObject(mem_dc, dib.into()) };
        Some(Self {
            mem_dc,
            dib,
            old_obj,
            bits: bits.cast::<u8>(),
            stride: (MAX_STRIP_W * 4) as usize,
        })
    }

    /// Samples the left/right/bottom outer strips around `island_rect_px` and returns
    /// average Rec. 709 luminance (`0.0..=1.0`), or `None` on secure/headless desktops.
    pub fn sample_luminance(
        &mut self,
        island_rect_px: RectI32,
        monitor_rect_px: RectI32,
    ) -> Option<f64> {
        let screen_dc = unsafe { GetDC(None) };
        if screen_dc.is_invalid() {
            return None;
        }

        let strips = compute_outer_strips(island_rect_px, monitor_rect_px);
        let mem_dc = self.mem_dc;
        let bits = self.bits;
        let stride = self.stride;
        let result = sample_strips_luminance(strips, |strip, w, h, emit| {
            if unsafe {
                BitBlt(
                    mem_dc,
                    0,
                    0,
                    w,
                    h,
                    Some(screen_dc),
                    strip.x,
                    strip.y,
                    SRCCOPY,
                )
            }
            .is_err()
            {
                return;
            }

            let buf_len = (h as usize - 1) * stride + (w as usize) * 4;
            let buf = unsafe { std::slice::from_raw_parts(bits, buf_len) };
            emit(buf, stride);
        });

        unsafe { ReleaseDC(None, screen_dc) };
        result
    }
}

#[cfg(windows)]
impl Drop for BackdropSampler {
    fn drop(&mut self) {
        if !self.mem_dc.is_invalid() {
            unsafe {
                let _ = SelectObject(self.mem_dc, self.old_obj);
                if !self.dib.is_invalid() {
                    let _ = DeleteObject(self.dib.into());
                }
                let _ = DeleteDC(self.mem_dc);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn solid_bgra_strip(w: usize, h: usize, b: u8, g: u8, r: u8) -> Vec<u8> {
        let mut buf = Vec::with_capacity(w * h * 4);
        for _ in 0..(w * h) {
            buf.extend_from_slice(&[b, g, r, 255]);
        }
        buf
    }

    #[test]
    fn empty_and_zero_dimension_strips_return_none() {
        let empty = sample_strips_luminance([None, None, None], |_, _, _, _| {
            panic!("should not visit None strips");
        });
        assert_eq!(empty, None);

        let degenerate = sample_strips_luminance(
            [
                Some(RectI32::new(0, 0, 0, 10)),
                Some(RectI32::new(0, 0, 10, 0)),
                Some(RectI32::new(0, 0, -5, 10)),
            ],
            |_, _, _, _| panic!("should not visit empty strips"),
        );
        assert_eq!(degenerate, None);

        // If BitBlt fails (callback does not emit), result is None.
        let failed_capture =
            sample_strips_luminance([Some(RectI32::new(0, 0, 8, 2))], |_, _, _, _| {});
        assert_eq!(failed_capture, None);
    }

    #[test]
    fn single_and_multi_strip_weighted_average() {
        let white_luma =
            sample_strips_luminance([Some(RectI32::new(0, 0, 4, 2))], |_, w, h, emit| {
                let buf = solid_bgra_strip(w as usize, h as usize, 255, 255, 255);
                emit(&buf, (w as usize) * 4);
            })
            .unwrap();
        assert!((white_luma - 1.0).abs() < 1e-6);

        // Strip 1: width 4, height 1, white -> weight = 4.div_ceil(2) = 2, luma = 1.0.
        // Strip 2: width 2, height 1, black -> weight = 2.div_ceil(2) = 1, luma = 0.0.
        // Weighted average = (2 * 1.0 + 1 * 0.0) / 3 = 2/3.
        let multi = sample_strips_luminance(
            [
                Some(RectI32::new(0, 0, 4, 1)),
                Some(RectI32::new(10, 0, 2, 1)),
            ],
            |strip, w, h, emit| {
                let buf = if strip.x == 0 {
                    solid_bgra_strip(w as usize, h as usize, 255, 255, 255)
                } else {
                    solid_bgra_strip(w as usize, h as usize, 0, 0, 0)
                };
                emit(&buf, (w as usize) * 4);
            },
        )
        .unwrap();
        assert!((multi - (2.0 / 3.0)).abs() < 1e-6);
    }

    #[test]
    fn odd_width_uses_div_ceil_two_weighting() {
        // Strip 1: width 3, height 1, white -> 3.div_ceil(2) = 2 samples.
        // Strip 2: width 1, height 1, black -> 1.div_ceil(2) = 1 sample.
        // Weighted average = 2 / 3 (whereas floor division would give 1 / 1 or 1 / 2).
        let avg = sample_strips_luminance(
            [
                Some(RectI32::new(0, 0, 3, 1)),
                Some(RectI32::new(1, 0, 1, 1)),
            ],
            |strip, w, h, emit| {
                let buf = if strip.x == 0 {
                    solid_bgra_strip(w as usize, h as usize, 255, 255, 255)
                } else {
                    solid_bgra_strip(w as usize, h as usize, 0, 0, 0)
                };
                emit(&buf, (w as usize) * 4);
            },
        )
        .unwrap();
        assert!((avg - (2.0 / 3.0)).abs() < 1e-6);
    }

    #[test]
    fn oversized_strip_is_clamped_to_max_dimensions() {
        assert_eq!(
            clamp_strip_dimensions(MAX_STRIP_W + 500, MAX_STRIP_H + 100),
            Some((MAX_STRIP_W as usize, MAX_STRIP_H as usize))
        );

        let mut observed_dims = None;
        let luma = sample_strips_luminance(
            [Some(RectI32::new(
                0,
                0,
                MAX_STRIP_W + 250,
                MAX_STRIP_H + 40,
            ))],
            |_, w, h, emit| {
                observed_dims = Some((w, h));
                let stride = (MAX_STRIP_W as usize) * 4;
                let buf = vec![0u8; stride * (h as usize)];
                emit(&buf, stride);
            },
        )
        .unwrap();
        assert_eq!(observed_dims, Some((MAX_STRIP_W, MAX_STRIP_H)));
        assert!((luma - 0.0).abs() < 1e-6);
    }

    #[test]
    fn finalize_weighted_luminance_clamps_to_unit_interval() {
        assert_eq!(finalize_weighted_luminance(0.0, 0), None);
        assert_eq!(finalize_weighted_luminance(-5.0, 2), Some(0.0));
        assert_eq!(finalize_weighted_luminance(5.0, 2), Some(1.0));
        assert_eq!(finalize_weighted_luminance(1.0, 4), Some(0.25));
    }
}
