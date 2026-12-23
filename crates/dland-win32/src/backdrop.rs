//! Reusable GDI outer-strip luminance sampler feeding `ContrastHysteresisState`.
//!
//! Strictly samples outside the island rectangle (`dland_core::contrast::compute_outer_strips`)
//! so changing the island between dark/light never triggers self-feedback flicker.

use dland_core::annotation::RectI32;
use dland_core::contrast::{average_bgra_luminance, compute_outer_strips};
use windows::Win32::Graphics::Gdi::{
    BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BitBlt, CreateCompatibleDC, CreateDIBSection,
    DIB_RGB_COLORS, DeleteDC, DeleteObject, GetDC, HBITMAP, HDC, HGDIOBJ, ReleaseDC, SRCCOPY,
    SelectObject,
};

const MAX_STRIP_W: i32 = 1600;
const MAX_STRIP_H: i32 = 256;

pub struct BackdropSampler {
    mem_dc: HDC,
    dib: HBITMAP,
    old_obj: HGDIOBJ,
    bits: *mut u8,
    stride: usize,
}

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
        let mut weighted_sum = 0.0f64;
        let mut total_weight = 0usize;

        for strip in strips.into_iter().flatten() {
            let w = strip.width.clamp(0, MAX_STRIP_W);
            let h = strip.height.clamp(0, MAX_STRIP_H);
            if w <= 0 || h <= 0 {
                continue;
            }
            if unsafe {
                BitBlt(
                    self.mem_dc,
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
                continue;
            }

            for row in 0..h as usize {
                let row_ptr = unsafe { self.bits.add(row * self.stride) };
                let row_slice = unsafe { std::slice::from_raw_parts(row_ptr, (w as usize) * 4) };
                if let Some(luma) = average_bgra_luminance(row_slice, 2) {
                    let count = (w as usize).div_ceil(2);
                    weighted_sum += luma * count as f64;
                    total_weight += count;
                }
            }
        }

        unsafe { ReleaseDC(None, screen_dc) };
        if total_weight == 0 {
            None
        } else {
            Some((weighted_sum / total_weight as f64).clamp(0.0, 1.0))
        }
    }
}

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
