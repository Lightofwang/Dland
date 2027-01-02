//! Zero-dependency pure-Rust offline QR code detector & decoder (ISO/IEC 18004, Versions 1–10).
//!
//! Designed specifically for desktop screenshots: handles arbitrary integer/fractional pixel
//! scale, padding, dark/light themes, 0°/90°/180°/270° orientations, all 4 EC levels (L/M/Q/H),
//! all 8 data masks, full GF(256) Reed-Solomon error correction, and Numeric / Alphanumeric /
//! Byte (UTF-8) payloads.

use dland_core::annotation::RectI32;

/// A decoded QR code payload and its bounding box in image pixel coordinates.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DecodedQrCode {
    pub payload: String,
    pub bounds: RectI32,
    pub version: u8,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum EcLevel {
    L,
    M,
    Q,
    H,
}

#[derive(Debug, Clone, Copy)]
struct FinderCandidate {
    cx: f32,
    cy: f32,
    module_size: f32,
    count: u32,
}

const MAX_QR_VERSION: usize = 10;
const FORMAT_MASK: u16 = 0x5412;
const MAX_QR_SCAN_DIM: usize = 2048;
const MAX_QR_SCAN_PIXELS: usize = 3_000_000;

fn choose_qr_downsample_step(w: usize, h: usize) -> usize {
    let pixels = w.saturating_mul(h);
    if w <= MAX_QR_SCAN_DIM && h <= MAX_QR_SCAN_DIM && pixels <= MAX_QR_SCAN_PIXELS {
        return 1;
    }
    let mut step = 1usize;
    while (w / step).max(1).saturating_mul((h / step).max(1)) > MAX_QR_SCAN_PIXELS
        || (w / step > MAX_QR_SCAN_DIM && h / step > MAX_QR_SCAN_DIM)
    {
        step += 1;
    }
    while step > 1 && (w / step < 21 || h / step < 21) {
        step -= 1;
    }
    step
}

fn bgra_to_luma(bgra: &[u8], w: usize, h: usize, step: usize) -> (usize, usize, Vec<u8>) {
    if step <= 1 {
        let luma: Vec<u8> = bgra[..(w * h * 4)]
            .as_chunks::<4>()
            .0
            .iter()
            .map(|px| {
                let b = px[0] as u32;
                let g = px[1] as u32;
                let r = px[2] as u32;
                ((54 * r + 183 * g + 19 * b) >> 8) as u8
            })
            .collect();
        return (w, h, luma);
    }

    let scan_w = (w / step).max(1);
    let scan_h = (h / step).max(1);
    let mut luma = Vec::with_capacity(scan_w * scan_h);
    let row_stride_bytes = w * 4;
    let offset_y = step / 2;
    let offset_x = step / 2;

    for dy in 0..scan_h {
        let sy = dy * step + offset_y;
        let row_start = sy * row_stride_bytes;
        let row_pixels = &bgra[row_start..row_start + row_stride_bytes]
            .as_chunks::<4>()
            .0;
        luma.extend(
            row_pixels
                .iter()
                .skip(offset_x)
                .step_by(step)
                .take(scan_w)
                .map(|px| {
                    let b = px[0] as u32;
                    let g = px[1] as u32;
                    let r = px[2] as u32;
                    ((54 * r + 183 * g + 19 * b) >> 8) as u8
                }),
        );
    }
    (scan_w, scan_h, luma)
}

fn remap_qr_bounds(bounds: RectI32, step: usize, orig_w: usize, orig_h: usize) -> RectI32 {
    if step <= 1 {
        return bounds;
    }
    let s = step as i32;
    let max_w = orig_w.min(i32::MAX as usize) as i32;
    let max_h = orig_h.min(i32::MAX as usize) as i32;
    let x0 = bounds.x.saturating_mul(s).clamp(0, max_w);
    let y0 = bounds.y.saturating_mul(s).clamp(0, max_h);
    let x1 = bounds
        .x
        .saturating_add(bounds.width)
        .saturating_mul(s)
        .clamp(x0, max_w);
    let y1 = bounds
        .y
        .saturating_add(bounds.height)
        .saturating_mul(s)
        .clamp(y0, max_h);
    RectI32::from_corners(x0, y0, x1, y1)
}

/// Scans a BGRA8 image for QR codes (Versions 1–10) and returns all unique decoded payloads.
pub fn decode_qr_codes_bgra(width: u32, height: u32, bgra: &[u8]) -> Vec<DecodedQrCode> {
    let w = width as usize;
    let h = height as usize;
    let Some(expected_bytes) = w.checked_mul(h).and_then(|n| n.checked_mul(4)) else {
        return Vec::new();
    };
    if w < 21 || h < 21 || bgra.len() < expected_bytes {
        return Vec::new();
    }

    // 1. Convert BGRA8 to Rec.709 grayscale luminance with bounded high-res downsampling.
    let step = choose_qr_downsample_step(w, h);
    let (scan_w, scan_h, luma) = bgra_to_luma(bgra, w, h, step);

    // 2. Compute Otsu global threshold; uniform frames have zero variance and cannot contain QRs.
    let Some(thresh) = otsu_threshold(&luma) else {
        return Vec::new();
    };

    // 3. Single-buffer binarization (reuses `luma` allocation in-place via `Vec::into_iter`).
    let mut bin: Vec<bool> = luma.into_iter().map(|v| v <= thresh).collect();

    // Pass 1: normal polarity (dark modules on light background). Early exit on hit.
    let mut results = detect_and_decode_binary(&bin, scan_w, scan_h);
    if results.is_empty() {
        // Pass 2: invert in-place for dark-mode white-on-black QR codes (zero extra allocation).
        for dark in &mut bin {
            *dark = !*dark;
        }
        results = detect_and_decode_binary(&bin, scan_w, scan_h);
    }

    if step > 1 {
        for qr in &mut results {
            qr.bounds = remap_qr_bounds(qr.bounds, step, w, h);
        }
    }
    results
}

fn otsu_threshold(luma: &[u8]) -> Option<u8> {
    let mut hist = [0u64; 256];
    for &v in luma {
        hist[v as usize] += 1;
    }
    let total = luma.len() as f64;
    let mut sum_all = 0.0f64;
    for (i, &c) in hist.iter().enumerate() {
        sum_all += (i as f64) * (c as f64);
    }

    let mut w_b = 0.0f64;
    let mut sum_b = 0.0f64;
    let mut best_var = 0.0f64;
    let mut best_t = None;
    for (t, &c) in hist.iter().enumerate() {
        w_b += c as f64;
        if w_b == 0.0 {
            continue;
        }
        let w_f = total - w_b;
        if w_f == 0.0 {
            break;
        }
        sum_b += (t as f64) * (c as f64);
        let m_b = sum_b / w_b;
        let m_f = (sum_all - sum_b) / w_f;
        let diff = m_b - m_f;
        let var = w_b * w_f * diff * diff;
        if var > best_var {
            best_var = var;
            best_t = Some(t as u8);
        }
    }
    best_t
}

fn detect_and_decode_binary(bin: &[bool], w: usize, h: usize) -> Vec<DecodedQrCode> {
    let finders = find_finder_patterns(bin, w, h);
    if finders.len() < 3 {
        return Vec::new();
    }

    let mut decoded = Vec::new();
    let n = finders.len().min(12);
    for i in 0..n {
        for j in (i + 1)..n {
            for k in (j + 1)..n {
                if let Some(qr) = try_decode_triplet(bin, w, h, finders[i], finders[j], finders[k])
                    && !decoded
                        .iter()
                        .any(|d: &DecodedQrCode| d.payload == qr.payload)
                {
                    decoded.push(qr);
                }
            }
        }
    }
    decoded
}

/// Scans horizontal rows for `1:1:3:1:1` dark-light-dark-light-dark runs, cross-checks
/// vertically for the same `1:1:3:1:1` ratio, and clusters nearby hits.
fn find_finder_patterns(bin: &[bool], w: usize, h: usize) -> Vec<FinderCandidate> {
    let mut candidates: Vec<FinderCandidate> = Vec::new();
    let step = if h > 900 { 2 } else { 1 };

    for y in (0..h).step_by(step) {
        let row = &bin[y * w..(y + 1) * w];
        let mut counts = [0u32; 5];
        let mut state = 0usize; // 0:D, 1:L, 2:D(3), 3:L, 4:D

        for (x, &dark) in row.iter().enumerate() {
            if dark {
                if state % 2 == 1 {
                    state += 1;
                }
                counts[state] += 1;
            } else if state.is_multiple_of(2) {
                if state == 4 {
                    if is_finder_ratio(&counts) {
                        let total: u32 = counts.iter().sum();
                        let cx = (x as f32)
                            - (counts[4] as f32)
                            - (counts[3] as f32)
                            - (counts[2] as f32) * 0.5;
                        let est_mod = total as f32 / 7.0;
                        if let Some((cy, v_mod)) = cross_check_vertical(bin, w, h, cx, y, est_mod) {
                            let mod_sz = (est_mod + v_mod) * 0.5;
                            if let Some((rcx, h_mod)) =
                                cross_check_horizontal(bin, w, h, cx, cy, mod_sz)
                            {
                                merge_finder(&mut candidates, rcx, cy, (mod_sz + h_mod) * 0.5);
                            }
                        }
                    }
                    counts[0] = counts[2];
                    counts[1] = counts[3];
                    counts[2] = counts[4];
                    counts[3] = 1;
                    counts[4] = 0;
                    state = 3;
                } else {
                    state += 1;
                    counts[state] += 1;
                }
            } else {
                counts[state] += 1;
            }
        }
        if state == 4 && is_finder_ratio(&counts) {
            let total: u32 = counts.iter().sum();
            let cx =
                (w as f32) - (counts[4] as f32) - (counts[3] as f32) - (counts[2] as f32) * 0.5;
            let est_mod = total as f32 / 7.0;
            if let Some((cy, v_mod)) = cross_check_vertical(bin, w, h, cx, y, est_mod) {
                let mod_sz = (est_mod + v_mod) * 0.5;
                if let Some((rcx, h_mod)) = cross_check_horizontal(bin, w, h, cx, cy, mod_sz) {
                    merge_finder(&mut candidates, rcx, cy, (mod_sz + h_mod) * 0.5);
                }
            }
        }
    }

    candidates.sort_by_key(|a| std::cmp::Reverse(a.count));
    candidates
}

#[inline]
fn is_finder_ratio(c: &[u32; 5]) -> bool {
    let total: u32 = c.iter().sum();
    if total < 7 {
        return false;
    }
    let m = total as f32 / 7.0;
    let tol = m * 0.55;
    (c[0] as f32 - m).abs() <= tol
        && (c[1] as f32 - m).abs() <= tol
        && (c[2] as f32 - 3.0 * m).abs() <= 3.0 * tol
        && (c[3] as f32 - m).abs() <= tol
        && (c[4] as f32 - m).abs() <= tol
}

fn cross_check_vertical(
    bin: &[bool],
    w: usize,
    h: usize,
    cx: f32,
    start_y: usize,
    est_mod: f32,
) -> Option<(f32, f32)> {
    let x = cx.round() as isize;
    if x < 0 || x as usize >= w {
        return None;
    }
    let x = x as usize;
    let mut c = [0u32; 5];
    let mut y = start_y as isize;

    while y >= 0 && bin[y as usize * w + x] {
        c[2] += 1;
        y -= 1;
    }
    if y < 0 {
        return None;
    }
    while y >= 0 && !bin[y as usize * w + x] {
        c[1] += 1;
        y -= 1;
    }
    if y < 0 || c[1] == 0 {
        return None;
    }
    while y >= 0 && bin[y as usize * w + x] {
        c[0] += 1;
        y -= 1;
    }
    if c[0] == 0 {
        return None;
    }

    let mut y2 = start_y as isize + 1;
    while (y2 as usize) < h && bin[y2 as usize * w + x] {
        c[2] += 1;
        y2 += 1;
    }
    if (y2 as usize) >= h {
        return None;
    }
    while (y2 as usize) < h && !bin[y2 as usize * w + x] {
        c[3] += 1;
        y2 += 1;
    }
    if (y2 as usize) >= h || c[3] == 0 {
        return None;
    }
    while (y2 as usize) < h && bin[y2 as usize * w + x] {
        c[4] += 1;
        y2 += 1;
    }
    if c[4] == 0 || !is_finder_ratio(&c) {
        return None;
    }
    let total: u32 = c.iter().sum();
    let v_mod = total as f32 / 7.0;
    if (v_mod - est_mod).abs() > est_mod * 0.45 {
        return None;
    }
    let cy = (y2 as f32) - (c[4] as f32) - (c[3] as f32) - (c[2] as f32) * 0.5;
    Some((cy, v_mod))
}

fn cross_check_horizontal(
    bin: &[bool],
    w: usize,
    h: usize,
    cx: f32,
    cy: f32,
    est_mod: f32,
) -> Option<(f32, f32)> {
    let y = cy.round() as isize;
    let start_x = cx.round() as isize;
    if y < 0 || y as usize >= h || start_x < 0 || start_x as usize >= w {
        return None;
    }
    let row = &bin[y as usize * w..(y as usize + 1) * w];
    let mut c = [0u32; 5];
    let mut x = start_x;
    while x >= 0 && row[x as usize] {
        c[2] += 1;
        x -= 1;
    }
    if x < 0 {
        return None;
    }
    while x >= 0 && !row[x as usize] {
        c[1] += 1;
        x -= 1;
    }
    if x < 0 || c[1] == 0 {
        return None;
    }
    while x >= 0 && row[x as usize] {
        c[0] += 1;
        x -= 1;
    }
    if c[0] == 0 {
        return None;
    }

    let mut x2 = start_x + 1;
    while (x2 as usize) < w && row[x2 as usize] {
        c[2] += 1;
        x2 += 1;
    }
    if (x2 as usize) >= w {
        return None;
    }
    while (x2 as usize) < w && !row[x2 as usize] {
        c[3] += 1;
        x2 += 1;
    }
    if (x2 as usize) >= w || c[3] == 0 {
        return None;
    }
    while (x2 as usize) < w && row[x2 as usize] {
        c[4] += 1;
        x2 += 1;
    }
    if c[4] == 0 || !is_finder_ratio(&c) {
        return None;
    }
    let total: u32 = c.iter().sum();
    let h_mod = total as f32 / 7.0;
    if (h_mod - est_mod).abs() > est_mod * 0.45 {
        return None;
    }
    let rcx = (x2 as f32) - (c[4] as f32) - (c[3] as f32) - (c[2] as f32) * 0.5;
    Some((rcx, h_mod))
}

fn merge_finder(list: &mut Vec<FinderCandidate>, cx: f32, cy: f32, mod_sz: f32) {
    for f in list.iter_mut() {
        let dist = ((f.cx - cx).powi(2) + (f.cy - cy).powi(2)).sqrt();
        if dist <= mod_sz * 2.5 && (f.module_size - mod_sz).abs() <= f.module_size * 0.5 {
            let n = f.count as f32;
            f.cx = (f.cx * n + cx) / (n + 1.0);
            f.cy = (f.cy * n + cy) / (n + 1.0);
            f.module_size = (f.module_size * n + mod_sz) / (n + 1.0);
            f.count += 1;
            return;
        }
    }
    list.push(FinderCandidate {
        cx,
        cy,
        module_size: mod_sz,
        count: 1,
    });
}

fn try_decode_triplet(
    bin: &[bool],
    w: usize,
    h: usize,
    a: FinderCandidate,
    b: FinderCandidate,
    c: FinderCandidate,
) -> Option<DecodedQrCode> {
    let avg_mod = (a.module_size + b.module_size + c.module_size) / 3.0;
    if avg_mod < 0.8 {
        return None;
    }
    let dist = |p: FinderCandidate, q: FinderCandidate| {
        ((p.cx - q.cx).powi(2) + (p.cy - q.cy).powi(2)).sqrt()
    };
    let dab = dist(a, b);
    let dbc = dist(b, c);
    let dca = dist(c, a);

    // Identify right-angle vertex (TL) opposite the longest hypotenuse.
    let (tl, p1, p2) = if dbc >= dab && dbc >= dca {
        (a, b, c)
    } else if dca >= dab && dca >= dbc {
        (b, a, c)
    } else {
        (c, a, b)
    };

    let v1x = p1.cx - tl.cx;
    let v1y = p1.cy - tl.cy;
    let v2x = p2.cx - tl.cx;
    let v2y = p2.cy - tl.cy;
    let l1 = (v1x * v1x + v1y * v1y).sqrt();
    let l2 = (v2x * v2x + v2y * v2y).sqrt();
    if l1 < avg_mod * 10.0 || l2 < avg_mod * 10.0 {
        return None;
    }
    if (l1 - l2).abs() > l1.max(l2) * 0.22 {
        return None;
    }
    // Check near-90° corner
    let cos_ang = (v1x * v2x + v1y * v2y) / (l1 * l2);
    if cos_ang.abs() > 0.22 {
        return None;
    }

    // Cross product `(p1 - tl) × (p2 - tl)` in screen coords (+X right, +Y down):
    // For TR = (1, 0) and BL = (0, 1), cross(TR, BL) = +1 > 0.
    let cross = v1x * v2y - v1y * v2x;
    let (tr, bl) = if cross > 0.0 { (p1, p2) } else { (p2, p1) };

    let est_dim = (((l1 + l2) * 0.5) / avg_mod).round() as i32 + 7;
    let base_ver = ((est_dim - 17) as f32 / 4.0).round() as i32;

    // Try estimated version and ±1 neighbors in case of fractional pixel rounding.
    for dv in [0i32, -1, 1] {
        let ver = base_ver + dv;
        if !(1..=MAX_QR_VERSION as i32).contains(&ver) {
            continue;
        }
        let version = ver as usize;
        let dim = 17 + 4 * version;
        let span = (dim - 7) as f32;
        // Affine basis from module coordinates `(col, row)` with TL finder center at `(3.5, 3.5)`:
        let ux = (tr.cx - tl.cx) / span;
        let uy = (tr.cy - tl.cy) / span;
        let vx = (bl.cx - tl.cx) / span;
        let vy = (bl.cy - tl.cy) / span;
        let ox = tl.cx - 3.5 * ux - 3.5 * vx;
        let oy = tl.cy - 3.5 * uy - 3.5 * vy;

        let mut grid = vec![false; dim * dim];
        for row in 0..dim {
            for col in 0..dim {
                let px = (ox + (col as f32 + 0.5) * ux + (row as f32 + 0.5) * vx).floor() as isize;
                let py = (oy + (col as f32 + 0.5) * uy + (row as f32 + 0.5) * vy).floor() as isize;
                if px >= 0 && (px as usize) < w && py >= 0 && (py as usize) < h {
                    grid[row * dim + col] = bin[py as usize * w + px as usize];
                }
            }
        }

        if let Some(payload) = decode_qr_matrix(&grid, version) {
            // Compute axis-aligned pixel bounding box of the 4 QR corners.
            let corners = [
                (ox, oy),
                (ox + dim as f32 * ux, oy + dim as f32 * uy),
                (ox + dim as f32 * vx, oy + dim as f32 * vy),
                (ox + dim as f32 * (ux + vx), oy + dim as f32 * (uy + vy)),
            ];
            let min_x = corners
                .iter()
                .map(|p| p.0)
                .fold(f32::INFINITY, f32::min)
                .floor() as i32;
            let min_y = corners
                .iter()
                .map(|p| p.1)
                .fold(f32::INFINITY, f32::min)
                .floor() as i32;
            let max_x = corners
                .iter()
                .map(|p| p.0)
                .fold(f32::NEG_INFINITY, f32::max)
                .ceil() as i32;
            let max_y = corners
                .iter()
                .map(|p| p.1)
                .fold(f32::NEG_INFINITY, f32::max)
                .ceil() as i32;
            return Some(DecodedQrCode {
                payload,
                bounds: RectI32::from_corners(
                    min_x.max(0),
                    min_y.max(0),
                    max_x.min(w as i32),
                    max_y.min(h as i32),
                ),
                version: version as u8,
            });
        }
    }
    None
}

/// Decodes a sampled `dim × dim` boolean QR matrix (true = dark module) for `version` (1..=10).
pub fn decode_qr_matrix(grid: &[bool], version: usize) -> Option<String> {
    if !(1..=MAX_QR_VERSION).contains(&version) {
        return None;
    }
    let dim = 17 + 4 * version;
    if grid.len() != dim * dim {
        return None;
    }

    let (ec_level, mask_id) = read_format_info(grid, dim)?;
    let func_mask = build_function_mask(version, dim);

    // Read codewords in upward/downward 2-column zigzag skipping vertical timing column 6.
    let raw_codewords = read_codewords(grid, &func_mask, dim, mask_id);
    let data_bytes = deinterleave_and_correct(&raw_codewords, version, ec_level)?;
    parse_payload_bits(&data_bytes, version)
}

fn read_format_info(grid: &[bool], dim: usize) -> Option<(EcLevel, u8)> {
    // Copy 1: around top-left finder
    let mut bits1 = 0u16;
    let coords1 = [
        (8, 0),
        (8, 1),
        (8, 2),
        (8, 3),
        (8, 4),
        (8, 5),
        (8, 7),
        (8, 8),
        (7, 8),
        (5, 8),
        (4, 8),
        (3, 8),
        (2, 8),
        (1, 8),
        (0, 8),
    ];
    for &(r, c) in &coords1 {
        bits1 = (bits1 << 1) | u16::from(grid[r * dim + c]);
    }

    // Copy 2 standard bit order: bit 14 at (dim-1,8)..bit 8 at (dim-7,8), bit 7 at (8,dim-8)..bit 0 at (8,dim-1).
    let mut bits2_std = 0u16;
    for r in ((dim - 7)..dim).rev() {
        bits2_std = (bits2_std << 1) | u16::from(grid[r * dim + 8]);
    }
    for c in (dim - 8)..dim {
        bits2_std = (bits2_std << 1) | u16::from(grid[8 * dim + c]);
    }

    // Reverse bits1 because coords1 walked LSB->MSB (`(8,0)` is bit 14? Wait: standard puts bit 14 at (8,0) and bit 0 at (0,8)!).
    // Let's check: bit 14 is at (8,0), bit 13 at (8,1)... bit 8 at (8,7), bit 7 at (8,8), bit 6 at (7,8)... bit 0 at (0,8).
    // So `bits1` already has bit 14 as MSB and bit 0 as LSB!
    let mut best_data = None;
    let mut best_dist = 4u32;
    for data in 0u16..32 {
        let code = encode_format_bits(data);
        let d1 = (bits1 ^ code).count_ones();
        let d2 = (bits2_std ^ code).count_ones();
        let d = d1.min(d2);
        if d < best_dist {
            best_dist = d;
            best_data = Some(data);
        }
    }
    let d = best_data?;
    let ec = match (d >> 3) & 0x3 {
        0b01 => EcLevel::L,
        0b00 => EcLevel::M,
        0b11 => EcLevel::Q,
        0b10 => EcLevel::H,
        _ => return None,
    };
    let mask = (d & 0x7) as u8;
    Some((ec, mask))
}

fn encode_format_bits(data5: u16) -> u16 {
    let mut rem = data5 << 10;
    for bit in (10..15).rev() {
        if ((rem >> bit) & 1) != 0 {
            rem ^= 0x537 << (bit - 10);
        }
    }
    ((data5 << 10) | rem) ^ FORMAT_MASK
}

fn alignment_centers(version: usize) -> &'static [usize] {
    match version {
        1 => &[],
        2 => &[6, 18],
        3 => &[6, 22],
        4 => &[6, 26],
        5 => &[6, 30],
        6 => &[6, 34],
        7 => &[6, 22, 38],
        8 => &[6, 24, 42],
        9 => &[6, 26, 46],
        10 => &[6, 28, 50],
        _ => &[],
    }
}

fn build_function_mask(version: usize, dim: usize) -> Vec<bool> {
    let mut m = vec![false; dim * dim];
    let mut mark_rect = |r0: usize, c0: usize, h: usize, w: usize| {
        for r in r0..(r0 + h).min(dim) {
            for c in c0..(c0 + w).min(dim) {
                m[r * dim + c] = true;
            }
        }
    };

    // 3 finders + separators + format info strips
    mark_rect(0, 0, 9, 9);
    mark_rect(0, dim - 8, 9, 8);
    mark_rect(dim - 8, 0, 8, 9);

    // Timing patterns
    mark_rect(6, 0, 1, dim);
    mark_rect(0, 6, dim, 1);

    // Alignment patterns
    let centers = alignment_centers(version);
    for &cy in centers {
        for &cx in centers {
            let overlaps_finder =
                (cy <= 8 && cx <= 8) || (cy <= 8 && cx >= dim - 9) || (cy >= dim - 9 && cx <= 8);
            if !overlaps_finder {
                mark_rect(cy - 2, cx - 2, 5, 5);
            }
        }
    }

    // Version info blocks (Version >= 7)
    if version >= 7 {
        mark_rect(0, dim - 11, 6, 3);
        mark_rect(dim - 11, 0, 3, 6);
    }

    m
}

#[inline]
fn mask_bit(mask_id: u8, r: usize, c: usize) -> bool {
    match mask_id {
        0 => (r + c).is_multiple_of(2),
        1 => r.is_multiple_of(2),
        2 => c.is_multiple_of(3),
        3 => (r + c).is_multiple_of(3),
        4 => ((r / 2) + (c / 3)).is_multiple_of(2),
        5 => ((r * c) % 2 + (r * c) % 3) == 0,
        6 => ((r * c) % 2 + (r * c) % 3).is_multiple_of(2),
        7 => ((r + c) % 2 + (r * c) % 3).is_multiple_of(2),
        _ => false,
    }
}

fn read_codewords(grid: &[bool], func_mask: &[bool], dim: usize, mask_id: u8) -> Vec<u8> {
    let mut out = Vec::new();
    let mut cur = 0u8;
    let mut bits = 0u8;
    let mut upward = true;
    let mut col = (dim as isize) - 1;

    while col > 0 {
        if col == 6 {
            col -= 1;
        }
        for step in 0..dim {
            let row = if upward { dim - 1 - step } else { step };
            for dx in [0isize, -1] {
                let c = (col + dx) as usize;
                if !func_mask[row * dim + c] {
                    let bit = grid[row * dim + c] ^ mask_bit(mask_id, row, c);
                    cur = (cur << 1) | u8::from(bit);
                    bits += 1;
                    if bits == 8 {
                        out.push(cur);
                        cur = 0;
                        bits = 0;
                    }
                }
            }
        }
        upward = !upward;
        col -= 2;
    }
    out
}

/// Block group `(total_codewords, data_codewords, num_blocks)`.
fn rs_block_groups(version: usize, ec: EcLevel) -> &'static [(usize, usize, usize)] {
    use EcLevel::*;
    match (version, ec) {
        (1, L) => &[(26, 19, 1)],
        (1, M) => &[(26, 16, 1)],
        (1, Q) => &[(26, 13, 1)],
        (1, H) => &[(26, 9, 1)],
        (2, L) => &[(44, 34, 1)],
        (2, M) => &[(44, 28, 1)],
        (2, Q) => &[(44, 22, 1)],
        (2, H) => &[(44, 16, 1)],
        (3, L) => &[(70, 55, 1)],
        (3, M) => &[(70, 44, 1)],
        (3, Q) => &[(35, 17, 2)],
        (3, H) => &[(35, 13, 2)],
        (4, L) => &[(100, 80, 1)],
        (4, M) => &[(50, 32, 2)],
        (4, Q) => &[(50, 24, 2)],
        (4, H) => &[(25, 9, 4)],
        (5, L) => &[(134, 108, 1)],
        (5, M) => &[(67, 43, 2)],
        (5, Q) => &[(33, 15, 2), (34, 16, 2)],
        (5, H) => &[(33, 11, 2), (34, 12, 2)],
        (6, L) => &[(86, 68, 2)],
        (6, M) => &[(43, 27, 4)],
        (6, Q) => &[(43, 19, 4)],
        (6, H) => &[(43, 15, 4)],
        (7, L) => &[(98, 78, 2)],
        (7, M) => &[(49, 31, 4)],
        (7, Q) => &[(32, 14, 2), (33, 15, 4)],
        (7, H) => &[(39, 13, 4), (40, 14, 1)],
        (8, L) => &[(121, 97, 2)],
        (8, M) => &[(60, 38, 2), (61, 39, 2)],
        (8, Q) => &[(40, 18, 4), (41, 19, 2)],
        (8, H) => &[(40, 14, 4), (41, 15, 2)],
        (9, L) => &[(146, 116, 2)],
        (9, M) => &[(58, 36, 3), (59, 37, 2)],
        (9, Q) => &[(36, 16, 4), (37, 17, 4)],
        (9, H) => &[(36, 12, 4), (37, 13, 4)],
        (10, L) => &[(86, 68, 2), (87, 69, 2)],
        (10, M) => &[(69, 43, 4), (70, 44, 1)],
        (10, Q) => &[(43, 19, 6), (44, 20, 2)],
        (10, H) => &[(43, 15, 6), (44, 16, 2)],
        _ => &[],
    }
}

fn deinterleave_and_correct(raw: &[u8], version: usize, ec: EcLevel) -> Option<Vec<u8>> {
    let groups = rs_block_groups(version, ec);
    if groups.is_empty() {
        return None;
    }
    let mut specs: Vec<(usize, usize)> = Vec::new();
    for &(total, data, count) in groups {
        for _ in 0..count {
            specs.push((total, data));
        }
    }
    let total_needed: usize = specs.iter().map(|(t, _)| *t).sum();
    if raw.len() < total_needed {
        return None;
    }

    let max_data = specs.iter().map(|(_, d)| *d).max().unwrap_or(0);
    let max_ec = specs.iter().map(|(t, d)| t - d).max().unwrap_or(0);
    let mut blocks: Vec<Vec<u8>> = specs.iter().map(|(t, _)| Vec::with_capacity(*t)).collect();

    let mut idx = 0usize;
    for col in 0..max_data {
        for (b, &(_, d)) in specs.iter().enumerate() {
            if col < d {
                blocks[b].push(raw[idx]);
                idx += 1;
            }
        }
    }
    for col in 0..max_ec {
        for (b, &(t, d)) in specs.iter().enumerate() {
            if col < (t - d) {
                blocks[b].push(raw[idx]);
                idx += 1;
            }
        }
    }

    let mut data_out = Vec::new();
    for (mut block, &(total, data)) in blocks.into_iter().zip(specs.iter()) {
        let ec_len = total - data;
        rs_correct_block(&mut block, ec_len)?;
        data_out.extend_from_slice(&block[..data]);
    }
    Some(data_out)
}

// --- GF(256) arithmetic (primitive polynomial 0x11D = x^8 + x^4 + x^3 + x^2 + 1) ---

struct Gf256 {
    exp: [u8; 512],
    log: [u8; 256],
}

fn gf() -> &'static Gf256 {
    static TABLE: std::sync::OnceLock<Gf256> = std::sync::OnceLock::new();
    TABLE.get_or_init(|| {
        let mut exp = [0u8; 512];
        let mut log = [0u8; 256];
        let mut x = 1u16;
        for i in 0..255 {
            exp[i] = x as u8;
            exp[i + 255] = x as u8;
            log[x as usize] = i as u8;
            x <<= 1;
            if (x & 0x100) != 0 {
                x ^= 0x11D;
            }
        }
        Gf256 { exp, log }
    })
}

#[inline]
fn gf_mul(a: u8, b: u8) -> u8 {
    if a == 0 || b == 0 {
        return 0;
    }
    let t = gf();
    t.exp[t.log[a as usize] as usize + t.log[b as usize] as usize]
}

#[inline]
fn gf_inv(a: u8) -> u8 {
    let t = gf();
    t.exp[255 - t.log[a as usize] as usize]
}

fn gf_poly_eval(poly: &[u8], x: u8) -> u8 {
    let mut acc = 0u8;
    for &c in poly {
        acc = gf_mul(acc, x) ^ c;
    }
    acc
}

/// Corrects up to `ec_len / 2` byte errors in-place in `msg` (length = `data + ec_len`).
fn rs_correct_block(msg: &mut [u8], ec_len: usize) -> Option<()> {
    let t = gf();
    let mut syndromes = vec![0u8; ec_len];
    let mut has_error = false;
    for (i, s) in syndromes.iter_mut().enumerate() {
        let val = gf_poly_eval(msg, t.exp[i]);
        *s = val;
        if val != 0 {
            has_error = true;
        }
    }
    if !has_error {
        return Some(());
    }

    // Berlekamp-Massey algorithm to find error locator polynomial C(x) (low-degree first).
    let mut c = vec![1u8];
    let mut b = vec![1u8];
    let mut l = 0usize;
    let mut m = 1usize;
    let mut b_discrep = 1u8;

    for n in 0..ec_len {
        let mut d = syndromes[n];
        for i in 1..=l {
            if i < c.len() {
                d ^= gf_mul(c[i], syndromes[n - i]);
            }
        }
        if d == 0 {
            m += 1;
        } else {
            let prev_c = c.clone();
            let coef = gf_mul(d, gf_inv(b_discrep));
            if c.len() < b.len() + m {
                c.resize(b.len() + m, 0);
            }
            for (i, &bi) in b.iter().enumerate() {
                c[i + m] ^= gf_mul(coef, bi);
            }
            if 2 * l <= n {
                l = n + 1 - l;
                b = prev_c;
                b_discrep = d;
                m = 1;
            } else {
                m += 1;
            }
        }
    }

    if l == 0 || l * 2 > ec_len {
        return None;
    }

    // Chien search: roots of C(x) are X_k^{-1} = alpha^{-pos}, where pos = 0..msg.len() from right.
    let n = msg.len();
    let mut err_positions = Vec::with_capacity(l);
    for pos in 0..n {
        let x_inv = t.exp[(255 - (pos % 255)) % 255];
        let mut eval = 0u8;
        let mut x_pow = 1u8;
        for &ci in &c {
            eval ^= gf_mul(ci, x_pow);
            x_pow = gf_mul(x_pow, x_inv);
        }
        if eval == 0 {
            err_positions.push(pos);
        }
    }
    if err_positions.len() != l {
        return None;
    }

    // Error evaluator polynomial Omega(x) = S(x) * C(x) mod x^{ec_len}
    let mut omega = vec![0u8; ec_len];
    for (i, &si) in syndromes.iter().enumerate() {
        for (j, &cj) in c.iter().enumerate() {
            if i + j < ec_len {
                omega[i + j] ^= gf_mul(si, cj);
            }
        }
    }

    // Formal derivative C'(x) in GF(2^8): odd-indexed coefficients shifted down by 1.
    for &pos in &err_positions {
        let x_inv = t.exp[(255 - (pos % 255)) % 255];
        let mut num = 0u8;
        let mut x_pow = 1u8;
        for &oi in &omega {
            num ^= gf_mul(oi, x_pow);
            x_pow = gf_mul(x_pow, x_inv);
        }

        let mut den = 0u8;
        let mut x_pow_even = 1u8;
        let x_inv_sq = gf_mul(x_inv, x_inv);
        for i in (1..c.len()).step_by(2) {
            den ^= gf_mul(c[i], x_pow_even);
            x_pow_even = gf_mul(x_pow_even, x_inv_sq);
        }
        if den == 0 {
            return None;
        }
        // QR codes use fcr = 0 (roots alpha^0..alpha^{ec_len-1}), so Forney's formula is
        // Y_k = X_k * Omega(X_k^{-1}) / Lambda'(X_k^{-1}).
        let x_k = t.exp[pos % 255];
        let mag = gf_mul(x_k, gf_mul(num, gf_inv(den)));
        msg[n - 1 - pos] ^= mag;
    }

    // Re-verify all syndromes are zero after correction.
    for &root in &t.exp[..ec_len] {
        if gf_poly_eval(msg, root) != 0 {
            return None;
        }
    }
    Some(())
}

struct BitReader<'a> {
    data: &'a [u8],
    bit_pos: usize,
}

impl<'a> BitReader<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self { data, bit_pos: 0 }
    }

    fn remaining(&self) -> usize {
        self.data
            .len()
            .saturating_mul(8)
            .saturating_sub(self.bit_pos)
    }

    fn read_bits(&mut self, n: usize) -> Option<u32> {
        if n > 32 || self.remaining() < n {
            return None;
        }
        let mut val = 0u32;
        for _ in 0..n {
            let byte = self.data[self.bit_pos / 8];
            let shift = 7 - (self.bit_pos % 8);
            val = (val << 1) | (((byte >> shift) & 1) as u32);
            self.bit_pos += 1;
        }
        Some(val)
    }
}

const ALPHANUM_TABLE: &[u8; 45] = b"0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

fn parse_payload_bits(data: &[u8], version: usize) -> Option<String> {
    let mut br = BitReader::new(data);
    let mut out_bytes: Vec<u8> = Vec::new();
    let v_idx = usize::from(version >= 10); // 0 for V1..=9, 1 for V10..=26

    while br.remaining() >= 4 {
        let mode = br.read_bits(4)?;
        match mode {
            0b0000 => break, // Terminator
            0b0001 => {
                // Numeric
                let count_bits = [10, 12][v_idx];
                let mut count = br.read_bits(count_bits)? as usize;
                while count >= 3 {
                    let v = br.read_bits(10)?;
                    if v >= 1000 {
                        return None;
                    }
                    out_bytes.push(b'0' + (v / 100) as u8);
                    out_bytes.push(b'0' + ((v / 10) % 10) as u8);
                    out_bytes.push(b'0' + (v % 10) as u8);
                    count -= 3;
                }
                if count == 2 {
                    let v = br.read_bits(7)?;
                    if v >= 100 {
                        return None;
                    }
                    out_bytes.push(b'0' + (v / 10) as u8);
                    out_bytes.push(b'0' + (v % 10) as u8);
                } else if count == 1 {
                    let v = br.read_bits(4)?;
                    if v >= 10 {
                        return None;
                    }
                    out_bytes.push(b'0' + v as u8);
                }
            }
            0b0010 => {
                // Alphanumeric
                let count_bits = [9, 11][v_idx];
                let mut count = br.read_bits(count_bits)? as usize;
                while count >= 2 {
                    let v = br.read_bits(11)? as usize;
                    if v >= 45 * 45 {
                        return None;
                    }
                    out_bytes.push(ALPHANUM_TABLE[v / 45]);
                    out_bytes.push(ALPHANUM_TABLE[v % 45]);
                    count -= 2;
                }
                if count == 1 {
                    let v = br.read_bits(6)? as usize;
                    if v >= 45 {
                        return None;
                    }
                    out_bytes.push(ALPHANUM_TABLE[v]);
                }
            }
            0b0100 => {
                // Byte mode (UTF-8 / ISO-8859-1)
                let count_bits = [8, 16][v_idx];
                let count = br.read_bits(count_bits)? as usize;
                for _ in 0..count {
                    out_bytes.push(br.read_bits(8)? as u8);
                }
            }
            0b0111 => {
                // ECI header (skip assignment number)
                let b0 = br.read_bits(8)?;
                if (b0 & 0x80) != 0 {
                    let _ = br.read_bits(8)?;
                    if (b0 & 0x40) != 0 {
                        let _ = br.read_bits(8)?;
                    }
                }
            }
            _ => return None,
        }
    }

    if out_bytes.is_empty() {
        return None;
    }
    Some(String::from_utf8_lossy(&out_bytes).into_owned())
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// Generates a synthetic BGRA QR code image for cross-module unit tests (e.g. `ocr::tests`).
    pub(crate) fn encode_test_qr_bgra(
        payload: &[u8],
        version: usize,
        scale: usize,
        margin: usize,
    ) -> (u32, u32, Vec<u8>) {
        let (dim, grid) = encode_test_qr(payload, version, EcLevel::M, 2);
        render_qr_to_bgra(dim, &grid, scale, margin)
    }

    /// Minimal spec-compliant QR Versions 1-10 byte-mode encoder (including multi-block
    /// and 2-group RS interleaving) for round-trip tests.
    fn encode_test_qr(
        payload: &[u8],
        version: usize,
        ec: EcLevel,
        mask_id: u8,
    ) -> (usize, Vec<bool>) {
        let dim = 17 + 4 * version;
        let groups = rs_block_groups(version, ec);
        let total_data_cw: usize = groups.iter().map(|&(_, d, b)| d * b).sum();

        // Build data bitstream: Byte mode (0100) + 8/16-bit count + bytes + terminator + pad
        let mut bits = Vec::new();
        let push_bits = |v: &mut Vec<bool>, val: u32, n: usize| {
            for i in (0..n).rev() {
                v.push(((val >> i) & 1) != 0);
            }
        };
        push_bits(&mut bits, 0b0100, 4);
        push_bits(
            &mut bits,
            payload.len() as u32,
            if version >= 10 { 16 } else { 8 },
        );
        for &b in payload {
            push_bits(&mut bits, b as u32, 8);
        }
        let max_bits = total_data_cw * 8;
        let term = (max_bits - bits.len()).min(4);
        push_bits(&mut bits, 0, term);
        while !bits.len().is_multiple_of(8) {
            bits.push(false);
        }
        let mut data = Vec::with_capacity(total_data_cw);
        for chunk in bits.as_chunks::<8>().0 {
            let mut b = 0u8;
            for &bit in chunk {
                b = (b << 1) | u8::from(bit);
            }
            data.push(b);
        }
        let pads = [0xECu8, 0x11u8];
        let mut pi = 0;
        while data.len() < total_data_cw {
            data.push(pads[pi % 2]);
            pi += 1;
        }

        // Split data across RS block groups, compute per-block EC, then interleave per ISO/IEC 18004.
        let t = gf();
        let mut data_blocks: Vec<Vec<u8>> = Vec::new();
        let mut ec_blocks: Vec<Vec<u8>> = Vec::new();
        let mut offset = 0usize;
        for &(total_cw, data_cw, blocks) in groups {
            let ec_cw = total_cw - data_cw;
            let mut gen_poly = vec![1u8];
            for &root in &t.exp[..ec_cw] {
                let mut next = vec![0u8; gen_poly.len() + 1];
                for (k, &g) in gen_poly.iter().enumerate() {
                    next[k] ^= g;
                    next[k + 1] ^= gf_mul(g, root);
                }
                gen_poly = next;
            }
            for _ in 0..blocks {
                let blk = data[offset..offset + data_cw].to_vec();
                offset += data_cw;
                let mut rem = vec![0u8; ec_cw];
                for &d in &blk {
                    let factor = d ^ rem[0];
                    rem.rotate_left(1);
                    rem[ec_cw - 1] = 0;
                    for i in 0..ec_cw {
                        rem[i] ^= gf_mul(gen_poly[i + 1], factor);
                    }
                }
                data_blocks.push(blk);
                ec_blocks.push(rem);
            }
        }

        let max_data_len = data_blocks.iter().map(|b| b.len()).max().unwrap_or(0);
        let max_ec_len = ec_blocks.iter().map(|b| b.len()).max().unwrap_or(0);
        let mut codewords = Vec::new();
        for i in 0..max_data_len {
            for blk in &data_blocks {
                if i < blk.len() {
                    codewords.push(blk[i]);
                }
            }
        }
        for i in 0..max_ec_len {
            for blk in &ec_blocks {
                if i < blk.len() {
                    codewords.push(blk[i]);
                }
            }
        }

        // Place function patterns
        let func = build_function_mask(version, dim);
        let mut grid = vec![false; dim * dim];
        let place_finder = |g: &mut [bool], r0: usize, c0: usize| {
            for r in 0..7 {
                for c in 0..7 {
                    let dark = r == 0
                        || r == 6
                        || c == 0
                        || c == 6
                        || ((2..=4).contains(&r) && (2..=4).contains(&c));
                    g[(r0 + r) * dim + (c0 + c)] = dark;
                }
            }
        };
        place_finder(&mut grid, 0, 0);
        place_finder(&mut grid, 0, dim - 7);
        place_finder(&mut grid, dim - 7, 0);
        for i in 8..(dim - 8) {
            let dark = i.is_multiple_of(2);
            grid[6 * dim + i] = dark;
            grid[i * dim + 6] = dark;
        }
        grid[(dim - 8) * dim + 8] = true; // dark module
        let centers = alignment_centers(version);
        for &cy in centers {
            for &cx in centers {
                let ov = (cy <= 8 && cx <= 8)
                    || (cy <= 8 && cx >= dim - 9)
                    || (cy >= dim - 9 && cx <= 8);
                if !ov {
                    for dr in -2isize..=2 {
                        for dc in -2isize..=2 {
                            let dark = dr.abs() == 2 || dc.abs() == 2 || (dr == 0 && dc == 0);
                            grid[(cy as isize + dr) as usize * dim + (cx as isize + dc) as usize] =
                                dark;
                        }
                    }
                }
            }
        }

        // Write format info
        let ec_bits = match ec {
            EcLevel::L => 0b01,
            EcLevel::M => 0b00,
            EcLevel::Q => 0b11,
            EcLevel::H => 0b10,
        };
        let fmt = encode_format_bits((ec_bits << 3) | (mask_id as u16));
        let coords1 = [
            (8, 0),
            (8, 1),
            (8, 2),
            (8, 3),
            (8, 4),
            (8, 5),
            (8, 7),
            (8, 8),
            (7, 8),
            (5, 8),
            (4, 8),
            (3, 8),
            (2, 8),
            (1, 8),
            (0, 8),
        ];
        for (i, &(r, c)) in coords1.iter().enumerate() {
            grid[r * dim + c] = ((fmt >> (14 - i)) & 1) != 0;
        }
        for i in 0..7 {
            grid[(dim - 1 - i) * dim + 8] = ((fmt >> (14 - i)) & 1) != 0;
        }
        for i in 0..8 {
            grid[8 * dim + (dim - 8 + i)] = ((fmt >> (7 - i)) & 1) != 0;
        }

        // Place masked data codewords in zigzag order
        let mut bit_idx = 0usize;
        let mut upward = true;
        let mut col = (dim as isize) - 1;
        while col > 0 {
            if col == 6 {
                col -= 1;
            }
            for step in 0..dim {
                let row = if upward { dim - 1 - step } else { step };
                for dx in [0isize, -1] {
                    let c = (col + dx) as usize;
                    if !func[row * dim + c] {
                        let raw_bit = if bit_idx < codewords.len() * 8 {
                            ((codewords[bit_idx / 8] >> (7 - (bit_idx % 8))) & 1) != 0
                        } else {
                            false
                        };
                        bit_idx += 1;
                        grid[row * dim + c] = raw_bit ^ mask_bit(mask_id, row, c);
                    }
                }
            }
            upward = !upward;
            col -= 2;
        }

        (dim, grid)
    }

    fn render_qr_to_bgra(
        dim: usize,
        grid: &[bool],
        scale: usize,
        margin: usize,
    ) -> (u32, u32, Vec<u8>) {
        let w = (dim + margin * 2) * scale;
        let h = w;
        let mut bgra = vec![255u8; w * h * 4];
        for r in 0..dim {
            for c in 0..dim {
                if grid[r * dim + c] {
                    for dy in 0..scale {
                        for dx in 0..scale {
                            let x = (margin + c) * scale + dx;
                            let y = (margin + r) * scale + dy;
                            let off = (y * w + x) * 4;
                            bgra[off] = 16;
                            bgra[off + 1] = 16;
                            bgra[off + 2] = 16;
                            bgra[off + 3] = 255;
                        }
                    }
                }
            }
        }
        (w as u32, h as u32, bgra)
    }

    #[test]
    fn decodes_scaled_utf8_url_qr_from_bgra_screenshot() {
        let url = "https://github.com/Lightofwang/Dland";
        let (dim, grid) = encode_test_qr(url.as_bytes(), 3, EcLevel::L, 2);
        let (w, h, bgra) = render_qr_to_bgra(dim, &grid, 4, 5);
        let found = decode_qr_codes_bgra(w, h, &bgra);
        assert_eq!(found.len(), 1);
        assert_eq!(found[0].payload, url);
        assert_eq!(found[0].version, 3);
    }

    #[test]
    fn reed_solomon_recovers_corrupted_modules_and_utf8_chinese_text() {
        let text = "你好DLAND!";
        let (dim, mut grid) = encode_test_qr(text.as_bytes(), 2, EcLevel::M, 5);
        // Corrupt 4 data modules (still well within M-level RS error-correction capacity).
        for &(r, c) in &[(12, 12), (13, 14), (15, 11), (10, 16)] {
            grid[r * dim + c] = !grid[r * dim + c];
        }
        let decoded = decode_qr_matrix(&grid, 2).expect("RS should recover corrupted modules");
        assert_eq!(decoded, text);
    }

    #[test]
    fn decodes_dark_mode_inverted_and_rotated_qr_codes() {
        let payload = "https://dland.app/dark-mode";
        let (dim, grid) = encode_test_qr(payload.as_bytes(), 3, EcLevel::M, 1);
        let (w, h, mut bgra) = render_qr_to_bgra(dim, &grid, 4, 5);
        // Invert RGB channels to simulate a white-on-black dark-mode QR code.
        for px in bgra.as_chunks_mut::<4>().0 {
            px[0] = 255 - px[0];
            px[1] = 255 - px[1];
            px[2] = 255 - px[2];
        }
        let found = decode_qr_codes_bgra(w, h, &bgra);
        assert_eq!(found.len(), 1);
        assert_eq!(found[0].payload, payload);

        // Rotate the QR matrix 90 degrees clockwise and verify decoder orientation handling.
        let mut rot = vec![false; dim * dim];
        for r in 0..dim {
            for c in 0..dim {
                rot[c * dim + (dim - 1 - r)] = grid[r * dim + c];
            }
        }
        let (rw, rh, r_bgra) = render_qr_to_bgra(dim, &rot, 4, 5);
        let found_rot = decode_qr_codes_bgra(rw, rh, &r_bgra);
        assert_eq!(found_rot.len(), 1);
        assert_eq!(found_rot[0].payload, payload);
    }

    #[test]
    fn decodes_multi_block_two_group_rs_qr_with_errors() {
        // Version 5-Q uses 2 distinct RS groups: 2 blocks of (33, 15) + 2 blocks of (34, 16) = 4 interleaved blocks.
        let payload = "DLAND Multi-Block RS Test 2026!";
        let (dim, mut grid) = encode_test_qr(payload.as_bytes(), 5, EcLevel::Q, 3);
        // Flip 6 data modules scattered across interleaved blocks (well within Q-level correction).
        for &(r, c) in &[(12, 12), (14, 15), (17, 19), (20, 22), (25, 18), (11, 27)] {
            grid[r * dim + c] = !grid[r * dim + c];
        }
        let decoded = decode_qr_matrix(&grid, 5).expect("multi-block 2-group RS should recover");
        assert_eq!(decoded, payload);
    }

    #[test]
    fn decodes_numeric_alphanumeric_eci_and_v10_payload_bitstreams() {
        let push = |bits: &mut Vec<bool>, val: u32, n: usize| {
            for i in (0..n).rev() {
                bits.push(((val >> i) & 1) != 0);
            }
        };
        let to_bytes = |mut bits: Vec<bool>| -> Vec<u8> {
            while !bits.len().is_multiple_of(8) {
                bits.push(false);
            }
            bits.as_chunks::<8>()
                .0
                .iter()
                .map(|c| c.iter().fold(0u8, |acc, &b| (acc << 1) | u8::from(b)))
                .collect()
        };

        // Numeric (0001): "12345" -> 3 digits (123 in 10 bits) + 2 digits (45 in 7 bits)
        let mut num_bits = Vec::new();
        push(&mut num_bits, 0b0001, 4);
        push(&mut num_bits, 5, 10);
        push(&mut num_bits, 123, 10);
        push(&mut num_bits, 45, 7);
        push(&mut num_bits, 0, 4);
        assert_eq!(
            parse_payload_bits(&to_bytes(num_bits), 1).as_deref(),
            Some("12345")
        );

        // Alphanumeric (0010): "AB1" -> ('A'=10, 'B'=11 => 10*45+11=461 in 11 bits) + ('1'=1 in 6 bits)
        let mut alpha_bits = Vec::new();
        push(&mut alpha_bits, 0b0010, 4);
        push(&mut alpha_bits, 3, 9);
        push(&mut alpha_bits, 10 * 45 + 11, 11);
        push(&mut alpha_bits, 1, 6);
        push(&mut alpha_bits, 0, 4);
        assert_eq!(
            parse_payload_bits(&to_bytes(alpha_bits), 1).as_deref(),
            Some("AB1")
        );

        // ECI (0111) UTF-8 (26) + Version 10 16-bit Byte mode (0100): "OK"
        let mut v10_bits = Vec::new();
        push(&mut v10_bits, 0b0111, 4);
        push(&mut v10_bits, 26, 8);
        push(&mut v10_bits, 0b0100, 4);
        push(&mut v10_bits, 2, 16);
        push(&mut v10_bits, b'O' as u32, 8);
        push(&mut v10_bits, b'K' as u32, 8);
        push(&mut v10_bits, 0, 4);
        assert_eq!(
            parse_payload_bits(&to_bytes(v10_bits), 10).as_deref(),
            Some("OK")
        );
    }

    #[test]
    fn decodes_version_1_and_versions_6_to_10_across_all_ec_levels() {
        let ec_levels = [EcLevel::L, EcLevel::M, EcLevel::Q, EcLevel::H];

        // Version 1 across all 4 EC levels (V1-H holds up to 7 bytes).
        for ec in ec_levels {
            let payload = format!("V1-{ec:?}");
            let (dim, grid) = encode_test_qr(payload.as_bytes(), 1, ec, 2);
            assert_eq!(dim, 21);
            let decoded = decode_qr_matrix(&grid, 1)
                .unwrap_or_else(|| panic!("V1-{ec:?} should decode cleanly"));
            assert_eq!(decoded, payload);
        }

        // Versions 6-10 across all 20 (version, ec) combinations, exercising V7+ version info
        // function mask exclusion and V10's 16-bit byte-mode length header.
        for version in 6..=10 {
            for ec in ec_levels {
                let payload = format!("DLAND-V{version}-{ec:?}");
                let (dim, grid) = encode_test_qr(payload.as_bytes(), version, ec, 3);
                assert_eq!(dim, 17 + 4 * version);
                let decoded = decode_qr_matrix(&grid, version)
                    .unwrap_or_else(|| panic!("V{version}-{ec:?} should decode cleanly"));
                assert_eq!(decoded, payload);
            }
        }
    }

    #[test]
    fn decodes_mask_0_and_mask_6_and_zero_right_margin_qr() {
        // Explicit round-trip coverage for mask 0 and mask 6.
        for mask_id in [0u8, 6u8] {
            let payload = format!("mask-{mask_id}-payload");
            let (_, grid) = encode_test_qr(payload.as_bytes(), 2, EcLevel::M, mask_id);
            let decoded = decode_qr_matrix(&grid, 2)
                .unwrap_or_else(|| panic!("mask {mask_id} should decode cleanly"));
            assert_eq!(decoded, payload);
        }

        // Zero-margin BGRA image so the right-side finder ends at x == w (end-of-row flush).
        let payload = "https://dland.app/zero-margin";
        let (dim, grid) = encode_test_qr(payload.as_bytes(), 3, EcLevel::M, 0);
        let (w, h, bgra) = render_qr_to_bgra(dim, &grid, 4, 0);
        let found = decode_qr_codes_bgra(w, h, &bgra);
        assert_eq!(found.len(), 1);
        assert_eq!(found[0].payload, payload);
        assert_eq!(found[0].version, 3);
    }

    #[test]
    fn parse_payload_bits_handles_single_digit_multibyte_eci_and_empty() {
        let push = |bits: &mut Vec<bool>, val: u32, n: usize| {
            for i in (0..n).rev() {
                bits.push(((val >> i) & 1) != 0);
            }
        };
        let to_bytes = |mut bits: Vec<bool>| -> Vec<u8> {
            while !bits.len().is_multiple_of(8) {
                bits.push(false);
            }
            bits.as_chunks::<8>()
                .0
                .iter()
                .map(|c| c.iter().fold(0u8, |acc, &b| (acc << 1) | u8::from(b)))
                .collect()
        };

        // Numeric mode with single remaining digit (count == 1): "1234" -> 123 (10b) + 4 (4b)
        let mut num1_bits = Vec::new();
        push(&mut num1_bits, 0b0001, 4);
        push(&mut num1_bits, 4, 10);
        push(&mut num1_bits, 123, 10);
        push(&mut num1_bits, 4, 4);
        push(&mut num1_bits, 0, 4);
        assert_eq!(
            parse_payload_bits(&to_bytes(num1_bits), 1).as_deref(),
            Some("1234")
        );

        // 2-byte ECI header (b0 has bit 7 set, bit 6 clear) + Byte mode "2B"
        let mut eci2_bits = Vec::new();
        push(&mut eci2_bits, 0b0111, 4);
        push(&mut eci2_bits, 0x80, 8);
        push(&mut eci2_bits, 0x01, 8);
        push(&mut eci2_bits, 0b0100, 4);
        push(&mut eci2_bits, 2, 8);
        push(&mut eci2_bits, b'2' as u32, 8);
        push(&mut eci2_bits, b'B' as u32, 8);
        push(&mut eci2_bits, 0, 4);
        assert_eq!(
            parse_payload_bits(&to_bytes(eci2_bits), 1).as_deref(),
            Some("2B")
        );

        // 3-byte ECI header (b0 has bits 7 and 6 set) + Byte mode "3B"
        let mut eci3_bits = Vec::new();
        push(&mut eci3_bits, 0b0111, 4);
        push(&mut eci3_bits, 0xC0, 8);
        push(&mut eci3_bits, 0x01, 8);
        push(&mut eci3_bits, 0x02, 8);
        push(&mut eci3_bits, 0b0100, 4);
        push(&mut eci3_bits, 2, 8);
        push(&mut eci3_bits, b'3' as u32, 8);
        push(&mut eci3_bits, b'B' as u32, 8);
        push(&mut eci3_bits, 0, 4);
        assert_eq!(
            parse_payload_bits(&to_bytes(eci3_bits), 1).as_deref(),
            Some("3B")
        );

        // Empty / terminator-only payloads return None.
        assert!(parse_payload_bits(&[], 1).is_none());
        assert!(parse_payload_bits(&[0x00], 1).is_none());
    }

    fn blit_qr_into_canvas(
        canvas: &mut [u8],
        canvas_w: usize,
        dst_x: usize,
        dst_y: usize,
        qr_w: usize,
        qr_h: usize,
        qr_bgra: &[u8],
    ) {
        for y in 0..qr_h {
            let src_off = y * qr_w * 4;
            let dst_off = ((dst_y + y) * canvas_w + dst_x) * 4;
            canvas[dst_off..dst_off + qr_w * 4]
                .copy_from_slice(&qr_bgra[src_off..src_off + qr_w * 4]);
        }
    }

    #[test]
    fn high_res_4k_and_scrolling_downsampling_remaps_bounds_accurately() {
        assert_eq!(choose_qr_downsample_step(1920, 1080), 1);
        assert_eq!(choose_qr_downsample_step(3840, 2160), 2);
        assert_eq!(choose_qr_downsample_step(1920, 6000), 2);
        assert_eq!(choose_qr_downsample_step(7680, 4320), 4);
        assert_eq!(choose_qr_downsample_step(2500, 100), 1);

        // 4K canvas with an embedded normal-polarity QR code at a known offset.
        let payload = "https://dland.app/4k-bounds-check";
        let (dim, grid) = encode_test_qr(payload.as_bytes(), 3, EcLevel::M, 2);
        let scale = 6;
        let margin = 4;
        let (qw, qh, q_bgra) = render_qr_to_bgra(dim, &grid, scale, margin);

        let w = 3840usize;
        let h = 2160usize;
        let mut canvas = vec![245u8; w * h * 4];
        let place_x = 1200usize;
        let place_y = 680usize;
        blit_qr_into_canvas(
            &mut canvas,
            w,
            place_x,
            place_y,
            qw as usize,
            qh as usize,
            &q_bgra,
        );

        let found = decode_qr_codes_bgra(w as u32, h as u32, &canvas);
        assert_eq!(
            found.len(),
            1,
            "expected exactly 1 unique decoded QR on 4K canvas"
        );
        assert_eq!(found[0].payload, payload);
        assert_eq!(found[0].version, 3);

        // Expected QR code (excluding quiet margin) starts at place + margin*scale, size dim*scale.
        let expected_x = (place_x + margin * scale) as i32;
        let expected_y = (place_y + margin * scale) as i32;
        let expected_size = (dim * scale) as i32;
        let b = found[0].bounds;
        assert!(
            (b.x - expected_x).abs() <= 8 && (b.y - expected_y).abs() <= 8,
            "remapped origin {:?} deviated from expected ({}, {})",
            b,
            expected_x,
            expected_y
        );
        assert!(
            (b.width - expected_size).abs() <= 12 && (b.height - expected_size).abs() <= 12,
            "remapped size {:?} deviated from expected {}x{}",
            b,
            expected_size,
            expected_size
        );

        // Tall 1920x6000 scrolling capture with a dark-mode inverted QR code near the bottom.
        let sw = 1920usize;
        let sh = 6000usize;
        let mut scroll_canvas = vec![24u8; sw * sh * 4];
        let mut inv_qr = q_bgra;
        for px in inv_qr.as_chunks_mut::<4>().0 {
            px[0] = 255 - px[0];
            px[1] = 255 - px[1];
            px[2] = 255 - px[2];
        }
        let s_place_x = 640usize;
        let s_place_y = 4800usize;
        blit_qr_into_canvas(
            &mut scroll_canvas,
            sw,
            s_place_x,
            s_place_y,
            qw as usize,
            qh as usize,
            &inv_qr,
        );

        let found_scroll = decode_qr_codes_bgra(sw as u32, sh as u32, &scroll_canvas);
        assert_eq!(
            found_scroll.len(),
            1,
            "expected inverted QR decoded on 1920x6000 canvas"
        );
        assert_eq!(found_scroll[0].payload, payload);
        let sb = found_scroll[0].bounds;
        let exp_sx = (s_place_x + margin * scale) as i32;
        let exp_sy = (s_place_y + margin * scale) as i32;
        assert!(
            (sb.x - exp_sx).abs() <= 8 && (sb.y - exp_sy).abs() <= 8,
            "remapped scrolling origin {:?} deviated from expected ({}, {})",
            sb,
            exp_sx,
            exp_sy
        );
    }

    #[test]
    fn no_qr_large_patterned_frame_returns_empty_with_bounded_scan_dimensions() {
        // Synthetic patterned 4K desktop frame (non-uniform so Otsu runs, no QR present).
        let w = 3840usize;
        let h = 2160usize;
        let step = choose_qr_downsample_step(w, h);
        let (scan_w, scan_h) = (w / step, h / step);
        assert!(scan_w * scan_h <= MAX_QR_SCAN_PIXELS);

        let mut bgra = vec![235u8; w * h * 4];
        // Paint a dark title bar and sidebar to produce non-zero luminance variance.
        for y in 0..80 {
            for x in 0..w {
                let off = (y * w + x) * 4;
                bgra[off] = 32;
                bgra[off + 1] = 32;
                bgra[off + 2] = 36;
                bgra[off + 3] = 255;
            }
        }
        assert!(decode_qr_codes_bgra(w as u32, h as u32, &bgra).is_empty());

        // Uniform blank image hits zero-variance fast path.
        let uniform = vec![255u8; 64 * 64 * 4];
        assert!(decode_qr_codes_bgra(64, 64, &uniform).is_empty());
    }

    #[test]
    #[ignore = "Release-mode performance benchmark for decode_qr_codes_bgra (1080p, 4K, 1920x6000)"]
    fn benchmark_decode_qr_codes_bgra_synthetic_desktops() {
        use std::time::Instant;

        fn make_desktop_bgra(w: usize, h: usize) -> Vec<u8> {
            let mut buf = vec![240u8; w * h * 4];
            // Add realistic desktop UI bands (dark header, text-like horizontal stripes, cards)
            // so Otsu threshold & finder scanner do real work.
            for y in 0..h {
                let row_off = y * w * 4;
                let band = if y < 64 {
                    28u8
                } else if (y % 48) < 12 {
                    60u8
                } else {
                    240u8
                };
                for x in 0..w {
                    let off = row_off + x * 4;
                    let v = if x < 260 && y >= 64 { 42u8 } else { band };
                    buf[off] = v;
                    buf[off + 1] = v;
                    buf[off + 2] = v;
                    buf[off + 3] = 255;
                }
            }
            buf
        }

        let cases = [
            ("1080p", 1920usize, 1080usize),
            ("4K", 3840usize, 2160usize),
            ("1920x6000", 1920usize, 6000usize),
        ];

        for (label, w, h) in cases {
            let bgra = make_desktop_bgra(w, h);
            // Warm up
            let _ = decode_qr_codes_bgra(w as u32, h as u32, &bgra);

            let iters = 20usize;
            let mut times_ms = Vec::with_capacity(iters);
            for _ in 0..iters {
                let t0 = Instant::now();
                let res = decode_qr_codes_bgra(w as u32, h as u32, &bgra);
                assert!(res.is_empty());
                times_ms.push(t0.elapsed().as_secs_f64() * 1000.0);
            }
            times_ms.sort_by(|a, b| a.total_cmp(b));
            let median = times_ms[iters / 2];
            let p95 = times_ms[((iters as f64 * 0.95).ceil() as usize - 1).min(iters - 1)];
            let step = choose_qr_downsample_step(w, h);
            let scan_pixels = (w / step) * (h / step);
            let alloc_mib = scan_pixels as f64 / (1024.0 * 1024.0);
            println!(
                "[QR bench] {label} ({w}x{h}, step={step}, scan={}x{}): median={median:.2} ms, p95={p95:.2} ms, buffer={alloc_mib:.2} MiB",
                w / step,
                h / step
            );
        }
    }
}
