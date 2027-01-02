//! GSMTC Media + opt-in Multi-source Lyrics + Pure-Rust 1024-point FFT / WASAPI Loopback spectrum.
//!
//! Design guarantees:
//! - Pure-Rust Radix-2 Cooley-Tukey 1024-point FFT with zero external DSP crates.
//! - WASAPI Loopback capture runs **strictly while audio is playing** (`pulse_enabled && Playing`);
//!   when paused/stopped/idle the `IAudioClient` is released and the worker sleeps on a `Condvar` (0% CPU).
//! - Online lyrics fetching (AMLL TTML / LRCLIB) is strictly opt-in (`config.lyrics_enabled == false`
//!   issues zero network requests).

use std::collections::HashMap;
#[cfg(any(windows, test))]
use std::collections::VecDeque;
use std::f32::consts::PI;
#[cfg(any(windows, test))]
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
#[cfg(any(windows, test))]
use std::sync::mpsc::{self, Receiver};
use std::sync::{Arc, LazyLock};
#[cfg(any(windows, test))]
use std::sync::{Condvar, Mutex};
#[cfg(any(windows, test))]
use std::time::{Duration, Instant};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::{AppConfig, build_track_lyric_offset_key};
use dland_core::lyrics::{LyricLine, LyricSourceKind, line_at, parse_lrc, present};
#[cfg(any(windows, test))]
use dland_core::lyrics::{
    TranslationAlignmentOutcome, attach_aligned_translations, has_explicit_instrumental_title,
    parse_ttml,
};

#[cfg(any(windows, test))]
use crate::http::url_encode_component;

pub const FFT_SIZE: usize = 1024;
pub const SPECTRUM_BARS: usize = 8;

/// Performs an in-place iterative Radix-2 Cooley-Tukey FFT on `FFT_SIZE` complex samples.
pub fn fft_radix2_in_place(re: &mut [f32; FFT_SIZE], im: &mut [f32; FFT_SIZE]) {
    // Bit-reversal permutation
    let mut j = 0usize;
    for i in 1..FFT_SIZE {
        let mut bit = FFT_SIZE >> 1;
        while j & bit != 0 {
            j ^= bit;
            bit >>= 1;
        }
        j ^= bit;
        if i < j {
            re.swap(i, j);
            im.swap(i, j);
        }
    }

    // Butterfly stages
    let mut len = 2usize;
    while len <= FFT_SIZE {
        let half = len >> 1;
        let angle_step = -2.0 * PI / (len as f32);
        let wlen_re = angle_step.cos();
        let wlen_im = angle_step.sin();

        let mut start = 0usize;
        while start < FFT_SIZE {
            let mut w_re = 1.0f32;
            let mut w_im = 0.0f32;
            for k in 0..half {
                let u_idx = start + k;
                let v_idx = u_idx + half;
                let u_re = re[u_idx];
                let u_im = im[u_idx];
                let v_re = re[v_idx] * w_re - im[v_idx] * w_im;
                let v_im = re[v_idx] * w_im + im[v_idx] * w_re;

                re[u_idx] = u_re + v_re;
                im[u_idx] = u_im + v_im;
                re[v_idx] = u_re - v_re;
                im[v_idx] = u_im - v_im;

                let next_re = w_re * wlen_re - w_im * wlen_im;
                let next_im = w_re * wlen_im + w_im * wlen_re;
                w_re = next_re;
                w_im = next_im;
            }
            start += len;
        }
        len <<= 1;
    }
}

const FFT_MAG_NORM: f32 = 1.0 / (FFT_SIZE as f32 * 0.25);

/// Precomputed 1024-point Hann window coefficients (`0.5 * (1 - cos(2*pi*i/(N-1)))`).
static HANN_WINDOW_1024: LazyLock<[f32; FFT_SIZE]> = LazyLock::new(|| {
    let denom = (FFT_SIZE - 1) as f32;
    std::array::from_fn(|i| 0.5 * (1.0 - (2.0 * PI * (i as f32) / denom).cos()))
});

#[derive(Debug, Clone, Copy, PartialEq)]
struct SpectrumBand {
    b0: usize,
    b1: usize,
    norm_divisor: f32,
}

/// Session-level precomputed FFT band plan for a fixed audio `sample_rate_hz`.
///
/// Precomputes the 8 logarithmic frequency band bin ranges (55 Hz .. min(14_000 Hz, Nyquist))
/// and per-band normalization divisors once per WASAPI loopback session, reusing the static
/// [`HANN_WINDOW_1024`] table on every frame.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SpectrumFftPlan {
    sample_rate_hz: u32,
    bands: [SpectrumBand; SPECTRUM_BARS],
}

impl SpectrumFftPlan {
    pub fn new(sample_rate_hz: u32) -> Self {
        if sample_rate_hz == 0 {
            return Self {
                sample_rate_hz: 0,
                bands: [SpectrumBand {
                    b0: 1,
                    b1: 2,
                    norm_divisor: 1.0,
                }; SPECTRUM_BARS],
            };
        }

        // 8 logarithmic band edges from 55 Hz to min(14_000 Hz, Nyquist).
        let nyquist = (sample_rate_hz as f32 * 0.5).max(1_000.0);
        let f_min = 55.0f32;
        let f_max = 14_000.0f32.min(nyquist);
        let ratio = (f_max / f_min).powf(1.0 / SPECTRUM_BARS as f32);
        let bin_hz = sample_rate_hz as f32 / FFT_SIZE as f32;

        let mut bands = [SpectrumBand {
            b0: 1,
            b1: 2,
            norm_divisor: 1.0,
        }; SPECTRUM_BARS];
        let mut lo_hz = f_min;
        for band in &mut bands {
            let hi_hz = lo_hz * ratio;
            let b0 = ((lo_hz / bin_hz).floor() as usize).clamp(1, FFT_SIZE / 2 - 1);
            let b1 = ((hi_hz / bin_hz).ceil() as usize).clamp(b0 + 1, FFT_SIZE / 2);
            *band = SpectrumBand {
                b0,
                b1,
                norm_divisor: (b1 - b0).max(1) as f32,
            };
            lo_hz = hi_hz;
        }

        Self {
            sample_rate_hz,
            bands,
        }
    }

    pub const fn sample_rate_hz(&self) -> u32 {
        self.sample_rate_hz
    }

    /// Computes 8 logarithmically spaced spectrum bar heights (`0.0..=1.0`) from mono PCM samples
    /// using the precomputed Hann window table, pure-Rust 1024-point Radix-2 FFT, and session band plan.
    pub fn compute_bars(&self, samples: &[f32]) -> [f32; SPECTRUM_BARS] {
        if samples.is_empty() || self.sample_rate_hz == 0 {
            return [0.0; SPECTRUM_BARS];
        }

        let hann = &*HANN_WINDOW_1024;
        let mut re = [0.0f32; FFT_SIZE];
        let mut im = [0.0f32; FFT_SIZE];
        let take = samples.len().min(FFT_SIZE);
        let offset = samples.len() - take;
        for i in 0..take {
            let s = samples[offset + i];
            let clamped = if s.is_finite() {
                s.clamp(-2.0, 2.0)
            } else {
                0.0
            };
            re[i] = clamped * hann[i];
        }

        fft_radix2_in_place(&mut re, &mut im);

        let mut bars = [0.0f32; SPECTRUM_BARS];
        for (bar, band) in bars.iter_mut().zip(self.bands.iter()) {
            let mut energy_sum = 0.0f32;
            let mut peak_mag = 0.0f32;
            for k in band.b0..band.b1 {
                let mag = (re[k] * re[k] + im[k] * im[k]).sqrt() * FFT_MAG_NORM;
                energy_sum += mag;
                if mag > peak_mag {
                    peak_mag = mag;
                }
            }
            let avg_mag = energy_sum / band.norm_divisor;
            let blended = peak_mag * 0.65 + avg_mag * 0.35;
            // Log compression: -54 dB floor to 0 dB ceiling.
            let db = 20.0 * (blended + 1e-6).log10();
            *bar = ((db + 54.0) / 54.0).clamp(0.0, 1.0);
        }
        bars
    }
}

/// Computes 8 logarithmically spaced spectrum bar heights (`0.0..=1.0`) from mono PCM samples
/// using a Hann-windowed 1024-point Radix-2 FFT.
pub fn compute_spectrum_bars_1024(samples: &[f32], sample_rate_hz: u32) -> [f32; SPECTRUM_BARS] {
    if samples.is_empty() || sample_rate_hz == 0 {
        return [0.0; SPECTRUM_BARS];
    }
    SpectrumFftPlan::new(sample_rate_hz).compute_bars(samples)
}

#[derive(Debug, Clone)]
pub struct SpectrumAnalyzer {
    smoothed: [f32; SPECTRUM_BARS],
}

impl Default for SpectrumAnalyzer {
    fn default() -> Self {
        Self::new()
    }
}

impl SpectrumAnalyzer {
    pub fn new() -> Self {
        Self {
            smoothed: [0.0; SPECTRUM_BARS],
        }
    }

    pub fn bars(&self) -> [f32; SPECTRUM_BARS] {
        self.smoothed
    }

    pub fn update_target(&mut self, target: [f32; SPECTRUM_BARS]) {
        for (cur, tgt) in self.smoothed.iter_mut().zip(target.iter()) {
            let t = if tgt.is_finite() {
                tgt.clamp(0.0, 1.0)
            } else {
                0.0
            };
            let alpha = if t > *cur { 0.62 } else { 0.22 };
            *cur += (t - *cur) * alpha;
            if *cur < 0.004 {
                *cur = 0.0;
            }
        }
    }

    pub fn decay_toward_zero(&mut self) -> bool {
        let mut active = false;
        for cur in &mut self.smoothed {
            *cur *= 0.72;
            if *cur < 0.008 {
                *cur = 0.0;
            } else {
                active = true;
            }
        }
        active
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum MediaPlaybackState {
    #[default]
    Stopped,
    Paused,
    Playing,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MediaCoverImage {
    pub width: u32,
    pub height: u32,
    /// Premultiplied 32-bit BGRA pixels (compact thumbnail, max 96x96).
    pub bgra_premul: Vec<u8>,
    pub accent_argb: u32,
}

/// Downsamples raw BGRA8 album cover to at most `max_dim x max_dim` and premultiplies alpha.
pub fn build_cover_thumbnail(
    width: u32,
    height: u32,
    bgra: &[u8],
    max_dim: u32,
) -> Option<MediaCoverImage> {
    if width == 0 || height == 0 || max_dim == 0 {
        return None;
    }
    let expected = (width as usize)
        .checked_mul(height as usize)?
        .checked_mul(4)?;
    if bgra.len() < expected {
        return None;
    }
    let scale = (max_dim as f32 / width.max(height) as f32).min(1.0);
    let dst_w = ((width as f32 * scale).round() as u32).max(1);
    let dst_h = ((height as f32 * scale).round() as u32).max(1);

    let mut out = vec![0u8; (dst_w as usize) * (dst_h as usize) * 4];
    for y in 0..dst_h {
        let sy = ((y as f32 / dst_h as f32) * height as f32).min((height - 1) as f32) as u32;
        for x in 0..dst_w {
            let sx = ((x as f32 / dst_w as f32) * width as f32).min((width - 1) as f32) as u32;
            let src_idx = ((sy as usize) * (width as usize) + (sx as usize)) * 4;
            let dst_idx = ((y as usize) * (dst_w as usize) + (x as usize)) * 4;
            let a = u16::from(bgra[src_idx + 3]);
            out[dst_idx] = ((u16::from(bgra[src_idx]) * a + 127) / 255) as u8;
            out[dst_idx + 1] = ((u16::from(bgra[src_idx + 1]) * a + 127) / 255) as u8;
            out[dst_idx + 2] = ((u16::from(bgra[src_idx + 2]) * a + 127) / 255) as u8;
            out[dst_idx + 3] = a as u8;
        }
    }
    let accent_argb = extract_dominant_accent_argb(&out);
    Some(MediaCoverImage {
        width: dst_w,
        height: dst_h,
        bgra_premul: out,
        accent_argb,
    })
}

/// Extracts a saturated dominant ARGB accent color from BGRA pixels (fallback `#38BDF8`).
pub fn extract_dominant_accent_argb(bgra: &[u8]) -> u32 {
    let mut r_sum = 0u64;
    let mut g_sum = 0u64;
    let mut b_sum = 0u64;
    let mut w_sum = 0u64;

    for px in bgra.as_chunks::<4>().0 {
        let b = u64::from(px[0]);
        let g = u64::from(px[1]);
        let r = u64::from(px[2]);
        let a = u64::from(px[3]);
        if a < 128 {
            continue;
        }
        let max_c = r.max(g).max(b);
        let min_c = r.min(g).min(b);
        let luma = (r * 299 + g * 587 + b * 114) / 1000;
        if !(32..=232).contains(&luma) {
            continue;
        }
        let sat = max_c - min_c;
        let weight = 1 + sat * sat / 64;
        r_sum += r * weight;
        g_sum += g * weight;
        b_sum += b * weight;
        w_sum += weight;
    }

    if w_sum == 0 {
        return 0xFF38BDF8;
    }
    let r = (r_sum / w_sum).clamp(48, 245) as u32;
    let g = (g_sum / w_sum).clamp(48, 245) as u32;
    let b = (b_sum / w_sum).clamp(48, 245) as u32;
    0xFF000000 | (r << 16) | (g << 8) | b
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MediaSnapshot {
    pub title: String,
    pub artist: String,
    pub album: String,
    pub source_app_id: String,
    pub playback: MediaPlaybackState,
    pub position_ms: i64,
    pub duration_ms: i64,
    pub captured_unix_ms: i64,
    pub cover: Option<Arc<MediaCoverImage>>,
}

impl MediaSnapshot {
    /// Compares all visually relevant fields, excluding `captured_unix_ms`.
    /// Short-circuits album cover comparison via `Arc::ptr_eq` before falling back to value equality.
    pub fn visual_eq(&self, other: &Self) -> bool {
        self.title == other.title
            && self.artist == other.artist
            && self.album == other.album
            && self.source_app_id == other.source_app_id
            && self.playback == other.playback
            && self.position_ms == other.position_ms
            && self.duration_ms == other.duration_ms
            && match (&self.cover, &other.cover) {
                (None, None) => true,
                (Some(a), Some(b)) => Arc::ptr_eq(a, b) || a == b,
                _ => false,
            }
    }

    pub fn track_key(&self) -> Option<String> {
        build_track_lyric_offset_key(
            Some(self.title.as_str()),
            if self.artist.is_empty() {
                None
            } else {
                Some(self.artist.as_str())
            },
            None,
        )
    }

    pub fn is_browser_source(&self) -> bool {
        let lower = self.source_app_id.to_ascii_lowercase();
        [
            "msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "arc", "browser",
        ]
        .iter()
        .any(|needle| lower.contains(needle))
    }

    pub fn interpolated_position_ms(&self, now_unix_ms: i64) -> i64 {
        let base = self.position_ms.max(0);
        let pos = if self.playback == MediaPlaybackState::Playing {
            let elapsed = now_unix_ms
                .saturating_sub(self.captured_unix_ms)
                .clamp(0, 60_000);
            base.saturating_add(elapsed)
        } else {
            base
        };
        if self.duration_ms > 0 {
            pos.min(self.duration_ms)
        } else {
            pos
        }
    }

    pub fn progress_ratio(&self, now_unix_ms: i64) -> Option<f32> {
        if self.duration_ms <= 0 {
            return None;
        }
        let pos = self.interpolated_position_ms(now_unix_ms);
        Some((pos as f32 / self.duration_ms as f32).clamp(0.0, 1.0))
    }
}

fn option_snapshot_visual_eq(a: Option<&MediaSnapshot>, b: Option<&MediaSnapshot>) -> bool {
    match (a, b) {
        (None, None) => true,
        (Some(lhs), Some(rhs)) => lhs.visual_eq(rhs),
        _ => false,
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MediaCommand {
    PlayPause,
    Next,
    Previous,
}

#[derive(Debug, Clone)]
pub struct LyricsBundle {
    pub track_key: String,
    pub source: LyricSourceKind,
    pub lines: Vec<LyricLine>,
}

/// Computes the effective lyric timing offset in ms:
/// selects either headphone or speaker global offset (mutually exclusive, matching Shima),
/// then adds any per-track override. Positive values delay lyrics to compensate for audio latency.
pub fn effective_lyric_offset_ms(
    cfg: &AppConfig,
    is_headphone: bool,
    track_key: Option<&str>,
) -> i64 {
    let base = if is_headphone {
        i64::from(cfg.lyric_offset_headphone_ms)
    } else {
        i64::from(cfg.lyric_offset_ms)
    };
    let per_track = track_key
        .and_then(|key| cfg.track_lyric_offsets_ms.get(key).copied())
        .map_or(0, i64::from);
    base + per_track
}

/// PCM sample format resolved from `WAVEFORMATEX` / `WAVEFORMATEXTENSIBLE::SubFormat`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PcmSampleEncoding {
    Float32,
    Int16,
    Int24,
    Int32,
}

/// Decodes interleaved multi-channel PCM frames into normalized mono `f32` samples (`-1.0..=1.0`).
pub fn decode_pcm_frames_to_mono(
    out: &mut Vec<f32>,
    bytes: &[u8],
    frames: usize,
    channels: usize,
    encoding: PcmSampleEncoding,
) {
    if frames == 0 || channels == 0 {
        return;
    }
    let bytes_per_sample = match encoding {
        PcmSampleEncoding::Int16 => 2usize,
        PcmSampleEncoding::Int24 => 3usize,
        PcmSampleEncoding::Int32 | PcmSampleEncoding::Float32 => 4usize,
    };
    let stride = channels.saturating_mul(bytes_per_sample);
    if stride == 0 {
        return;
    }
    let safe_frames = frames.min(bytes.len() / stride);
    out.reserve(safe_frames);
    let inv_ch = 1.0 / (channels as f32);

    match encoding {
        PcmSampleEncoding::Float32 => {
            for f in 0..safe_frames {
                let mut acc = 0.0f32;
                let base = f * stride;
                for c in 0..channels {
                    let idx = base + c * 4;
                    let s = f32::from_le_bytes([
                        bytes[idx],
                        bytes[idx + 1],
                        bytes[idx + 2],
                        bytes[idx + 3],
                    ]);
                    if s.is_finite() {
                        acc += s;
                    }
                }
                out.push(acc * inv_ch);
            }
        }
        PcmSampleEncoding::Int16 => {
            for f in 0..safe_frames {
                let mut acc = 0.0f32;
                let base = f * stride;
                for c in 0..channels {
                    let idx = base + c * 2;
                    let s = f32::from(i16::from_le_bytes([bytes[idx], bytes[idx + 1]])) / 32768.0;
                    acc += s;
                }
                out.push(acc * inv_ch);
            }
        }
        PcmSampleEncoding::Int24 => {
            for f in 0..safe_frames {
                let mut acc = 0.0f32;
                let base = f * stride;
                for c in 0..channels {
                    let idx = base + c * 3;
                    let sign = if (bytes[idx + 2] & 0x80) != 0 {
                        0xFF
                    } else {
                        0x00
                    };
                    let val =
                        i32::from_le_bytes([bytes[idx], bytes[idx + 1], bytes[idx + 2], sign]);
                    acc += (val as f32) / 8_388_608.0;
                }
                out.push(acc * inv_ch);
            }
        }
        PcmSampleEncoding::Int32 => {
            for f in 0..safe_frames {
                let mut acc = 0.0f32;
                let base = f * stride;
                for c in 0..channels {
                    let idx = base + c * 4;
                    let val = i32::from_le_bytes([
                        bytes[idx],
                        bytes[idx + 1],
                        bytes[idx + 2],
                        bytes[idx + 3],
                    ]);
                    acc += (val as f32) / 2_147_483_648.0;
                }
                out.push(acc * inv_ch);
            }
        }
    }
}

/// Parses an LRCLIB JSON response (object or search array) into synced [`LyricLine`]s.
pub fn parse_lrclib_json(json_text: &str) -> Vec<LyricLine> {
    let Ok(val) = serde_json::from_str::<serde_json::Value>(json_text) else {
        return Vec::new();
    };
    if let Some(synced) = val.get("syncedLyrics").and_then(serde_json::Value::as_str) {
        let lines = parse_lrc(synced, None);
        if !lines.is_empty() {
            return lines;
        }
    }
    if let Some(arr) = val.as_array() {
        for item in arr {
            if let Some(synced) = item.get("syncedLyrics").and_then(serde_json::Value::as_str) {
                let lines = parse_lrc(synced, None);
                if !lines.is_empty() {
                    return lines;
                }
            }
        }
    }
    Vec::new()
}

/// Extracts the best matching NetEase Cloud Music song ID from search JSON (`result.songs`).
pub fn parse_ncm_search_first_id(json_text: &str) -> Option<u64> {
    let val: serde_json::Value = serde_json::from_str(json_text).ok()?;
    val.get("result")?
        .get("songs")?
        .as_array()?
        .first()?
        .get("id")?
        .as_u64()
}

/// Parses NetEase Cloud Music `/api/song/lyric` JSON (`yrc`/`ytlrc` or `lrc`/`tlyric`).
pub fn parse_ncm_lyric_json(json_text: &str) -> Vec<LyricLine> {
    let Ok(val) = serde_json::from_str::<serde_json::Value>(json_text) else {
        return Vec::new();
    };
    let yrc = val
        .get("yrc")
        .and_then(|v| v.get("lyric"))
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty());
    let ytlrc = val
        .get("ytlrc")
        .and_then(|v| v.get("lyric"))
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty());
    let lrc = val
        .get("lrc")
        .and_then(|v| v.get("lyric"))
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty());
    let tlyric = val
        .get("tlyric")
        .and_then(|v| v.get("lyric"))
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty());

    if let Some(y) = yrc {
        let parsed = dland_core::lyrics::parse_yrc(y, ytlrc, tlyric);
        if !parsed.is_empty() {
            return parsed;
        }
    }
    if let Some(l) = lrc {
        return parse_lrc(l, tlyric);
    }
    Vec::new()
}

#[cfg(any(windows, test))]
#[derive(Debug, Clone, PartialEq, Eq)]
struct LyricsRequest {
    track_key: String,
    title: String,
    artist: String,
    duration_secs: i64,
    use_amll: bool,
    use_lrclib: bool,
}

#[cfg(any(windows, test))]
struct LyricsWorker {
    pending: Arc<(Mutex<Option<LyricsRequest>>, Condvar)>,
    shutdown: Arc<AtomicBool>,
    result_rx: Receiver<LyricsBundle>,
    thread: Option<std::thread::JoinHandle<()>>,
}

#[cfg(any(windows, test))]
impl LyricsWorker {
    fn start_with_fetcher<F>(fetcher: F) -> Self
    where
        F: Fn(LyricsRequest) -> LyricsBundle + Send + 'static,
    {
        let pending: Arc<(Mutex<Option<LyricsRequest>>, Condvar)> =
            Arc::new((Mutex::new(None), Condvar::new()));
        let shutdown = Arc::new(AtomicBool::new(false));
        let (result_tx, result_rx) = mpsc::channel();

        let pending_worker = Arc::clone(&pending);
        let shutdown_worker = Arc::clone(&shutdown);
        let thread = std::thread::Builder::new()
            .name("dland-lyrics".into())
            .spawn(move || {
                lyrics_worker_loop(pending_worker, shutdown_worker, result_tx, fetcher);
            })
            .ok();

        Self {
            pending,
            shutdown,
            result_rx,
            thread,
        }
    }

    fn submit(&self, req: LyricsRequest) {
        let (lock, cvar) = &*self.pending;
        if let Ok(mut guard) = lock.lock() {
            *guard = Some(req);
            cvar.notify_one();
        }
    }

    fn signal_shutdown(&self) {
        self.shutdown.store(true, Ordering::SeqCst);
        let (lock, cvar) = &*self.pending;
        if let Ok(mut guard) = lock.lock() {
            *guard = None;
            cvar.notify_all();
        }
    }

    fn stop(mut self) {
        self.signal_shutdown();
        if let Some(h) = self.thread.take() {
            let _ = h.join();
        }
    }
}

#[cfg(any(windows, test))]
impl Drop for LyricsWorker {
    fn drop(&mut self) {
        self.signal_shutdown();
    }
}

#[cfg(any(windows, test))]
fn lyrics_worker_loop<F>(
    pending: Arc<(Mutex<Option<LyricsRequest>>, Condvar)>,
    shutdown: Arc<AtomicBool>,
    result_tx: mpsc::Sender<LyricsBundle>,
    fetcher: F,
) where
    F: Fn(LyricsRequest) -> LyricsBundle,
{
    let (lock, cvar) = &*pending;
    loop {
        let req = {
            let Ok(mut guard) = lock.lock() else {
                break;
            };
            while guard.is_none() && !shutdown.load(Ordering::Acquire) {
                guard = match cvar.wait(guard) {
                    Ok(g) => g,
                    Err(_) => return,
                };
            }
            if shutdown.load(Ordering::Acquire) {
                break;
            }
            guard.take()
        };
        let Some(req) = req else {
            continue;
        };
        let bundle = fetcher(req);
        if shutdown.load(Ordering::Acquire) {
            break;
        }
        if result_tx.send(bundle).is_err() {
            break;
        }
    }
}

#[cfg(test)]
type TestLyricsFetcher = Arc<dyn Fn(LyricsRequest) -> LyricsBundle + Send + Sync>;

pub struct MediaProvider {
    latest: Option<MediaSnapshot>,
    lyrics_cache: HashMap<String, LyricsBundle>,
    #[cfg(any(windows, test))]
    in_flight_lyric_key: Option<String>,
    #[cfg(any(windows, test))]
    lyrics_worker: Option<LyricsWorker>,
    #[cfg(test)]
    test_lyrics_fetcher: Option<TestLyricsFetcher>,
    spectrum: SpectrumAnalyzer,
    is_headphone_output: bool,
    #[cfg(windows)]
    runtime: Option<win32::MediaRuntime>,
}

impl Default for MediaProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for MediaProvider {
    fn drop(&mut self) {
        #[cfg(any(windows, test))]
        if let Some(worker) = &self.lyrics_worker {
            worker.signal_shutdown();
        }
    }
}

impl MediaProvider {
    pub fn new() -> Self {
        Self {
            latest: None,
            lyrics_cache: HashMap::new(),
            #[cfg(any(windows, test))]
            in_flight_lyric_key: None,
            #[cfg(any(windows, test))]
            lyrics_worker: None,
            #[cfg(test)]
            test_lyrics_fetcher: None,
            spectrum: SpectrumAnalyzer::new(),
            is_headphone_output: false,
            #[cfg(windows)]
            runtime: None,
        }
    }

    pub fn start(&mut self) {
        #[cfg(windows)]
        {
            if self.runtime.is_none() {
                self.runtime = Some(win32::MediaRuntime::start());
            }
        }
    }

    pub fn stop(&mut self) {
        #[cfg(any(windows, test))]
        {
            self.in_flight_lyric_key = None;
            if let Some(worker) = self.lyrics_worker.take() {
                worker.stop();
            }
        }
        #[cfg(windows)]
        {
            if let Some(rt) = self.runtime.take() {
                rt.stop();
            }
        }
    }

    pub fn latest(&self) -> Option<&MediaSnapshot> {
        self.latest.as_ref()
    }

    pub fn spectrum_bars(&self) -> [f32; SPECTRUM_BARS] {
        self.spectrum.bars()
    }

    pub fn set_snapshot(&mut self, snap: Option<MediaSnapshot>) {
        self.latest = snap;
    }

    /// Applies a newly polled media snapshot if its visual state changed.
    /// Returns `false` and leaves `self.latest` untouched when only `captured_unix_ms` differs,
    /// avoiding redundant repaints while paused and preserving the interpolation anchor while playing.
    pub fn apply_snapshot(&mut self, new_snap: Option<MediaSnapshot>) -> bool {
        if option_snapshot_visual_eq(self.latest.as_ref(), new_snap.as_ref()) {
            return false;
        }
        self.latest = new_snap;
        true
    }

    pub fn set_lyrics_bundle(&mut self, bundle: LyricsBundle) {
        self.lyrics_cache.insert(bundle.track_key.clone(), bundle);
    }

    pub fn is_playing_visible(&self, cfg: &AppConfig) -> bool {
        if !cfg.media_enabled {
            return false;
        }
        let Some(snap) = &self.latest else {
            return false;
        };
        if cfg.ignore_browser_media && snap.is_browser_source() {
            return false;
        }
        snap.playback == MediaPlaybackState::Playing
    }

    pub fn send_command(&self, cmd: MediaCommand) {
        #[cfg(windows)]
        if let Some(rt) = &self.runtime {
            rt.send_command(cmd);
        }
        #[cfg(not(windows))]
        let _ = cmd;
    }

    /// Signals the WASAPI Loopback worker to immediately rebind to the new default render endpoint.
    pub fn notify_audio_device_changed(&self) {
        #[cfg(windows)]
        if let Some(rt) = &self.runtime {
            rt.notify_audio_device_changed();
        }
    }

    /// Explicitly enables or suspends the WASAPI Loopback 1024-pt FFT worker (e.g., when hidden
    /// or yielding to a fullscreen game so background CPU stays at 0%).
    pub fn set_loopback_active(&self, active: bool) {
        #[cfg(windows)]
        if let Some(rt) = &self.runtime {
            rt.set_loopback_active(active);
        }
        #[cfg(not(windows))]
        let _ = active;
    }

    /// Suspends or resumes the background GSMTC worker thread (e.g., when the island is hidden,
    /// yielding to fullscreen, or `media_enabled` is disabled) so idle wakeups stay at 0 Hz.
    pub fn set_suspended(&self, suspended: bool) {
        #[cfg(windows)]
        if let Some(rt) = &self.runtime {
            rt.set_suspended(suspended);
        }
        #[cfg(not(windows))]
        let _ = suspended;
    }

    /// Polls GSMTC session updates, playback-only WASAPI FFT bars, and opt-in lyrics worker.
    /// Returns `true` when the visual media state changed and a repaint is helpful.
    pub fn poll_updates(&mut self, cfg: &AppConfig, is_headphone: bool) -> bool {
        self.is_headphone_output = is_headphone;
        #[cfg(not(any(windows, test)))]
        let _ = cfg;
        #[cfg_attr(not(any(windows, test)), allow(unused_mut))]
        let mut dirty = false;

        #[cfg(windows)]
        {
            if let Some(new_snap) = self
                .runtime
                .as_ref()
                .and_then(win32::MediaRuntime::take_latest_snapshot)
                && self.apply_snapshot(new_snap)
            {
                dirty = true;
            }
            let want_loopback = self.is_playing_visible(cfg) && cfg.pulse_enabled;
            if let Some(rt) = &self.runtime {
                rt.set_loopback_active(want_loopback);
                if want_loopback {
                    if let Some(bars) = rt.take_spectrum_bars() {
                        self.spectrum.update_target(bars);
                        dirty = true;
                    }
                } else if self.spectrum.decay_toward_zero() {
                    dirty = true;
                }
            }
        }

        // Drain completed lyric bundles from the persistent worker thread if running.
        #[cfg(any(windows, test))]
        {
            let mut worker_disconnected = false;
            if let Some(worker) = &self.lyrics_worker {
                let current_key = self.latest.as_ref().and_then(MediaSnapshot::track_key);
                loop {
                    match worker.result_rx.try_recv() {
                        Ok(bundle) => {
                            if self.lyrics_cache.len() >= 64 {
                                self.lyrics_cache.clear();
                            }
                            let received_key = bundle.track_key.clone();
                            self.lyrics_cache.insert(received_key.clone(), bundle);
                            if self.in_flight_lyric_key.as_deref() == Some(received_key.as_str()) {
                                self.in_flight_lyric_key = None;
                            }
                            if current_key.as_deref() == Some(received_key.as_str()) {
                                dirty = true;
                            }
                        }
                        Err(mpsc::TryRecvError::Empty) => break,
                        Err(mpsc::TryRecvError::Disconnected) => {
                            worker_disconnected = true;
                            break;
                        }
                    }
                }
            }
            if worker_disconnected {
                self.lyrics_worker = None;
                self.in_flight_lyric_key = None;
            }
        }

        // Opt-in lyrics trigger (strictly zero HTTP requests and zero worker thread when `lyrics_enabled == false`).
        #[cfg(any(windows, test))]
        if cfg.lyrics_enabled
            && cfg.media_enabled
            && let Some(snap) = &self.latest
            && !(cfg.ignore_browser_media && snap.is_browser_source())
            && let Some(key) = snap.track_key()
            && !self.lyrics_cache.contains_key(&key)
            && self.in_flight_lyric_key.as_deref() != Some(key.as_str())
            && !has_explicit_instrumental_title(&snap.title)
        {
            let req = LyricsRequest {
                track_key: key.clone(),
                title: snap.title.clone(),
                artist: snap.artist.clone(),
                duration_secs: (snap.duration_ms / 1000).max(0),
                use_amll: cfg.lyrics_use_amll_ttml,
                use_lrclib: cfg.lyrics_use_lrclib,
            };
            self.submit_lyrics_request(key, req);
        }

        dirty
    }

    #[cfg(any(windows, test))]
    fn submit_lyrics_request(&mut self, key: String, req: LyricsRequest) {
        #[cfg(test)]
        if let Some(fetcher) = &self.test_lyrics_fetcher {
            self.in_flight_lyric_key = Some(key);
            let fetcher = Arc::clone(fetcher);
            let worker = self
                .lyrics_worker
                .get_or_insert_with(|| LyricsWorker::start_with_fetcher(move |r| fetcher(r)));
            worker.submit(req);
            return;
        }
        #[cfg(windows)]
        {
            self.in_flight_lyric_key = Some(key);
            let worker = self.lyrics_worker.get_or_insert_with(|| {
                LyricsWorker::start_with_fetcher(|r| {
                    win32::fetch_lyrics_blocking(
                        r.track_key,
                        &r.title,
                        &r.artist,
                        r.duration_secs,
                        r.use_amll,
                        r.use_lrclib,
                    )
                })
            });
            worker.submit(req);
        }
        #[cfg(not(windows))]
        let _ = (key, req);
    }

    pub fn current_lyric_pair(
        &self,
        cfg: &AppConfig,
        now_unix_ms: i64,
    ) -> (Option<String>, Option<String>) {
        if !cfg.lyrics_enabled {
            return (None, None);
        }
        let Some(snap) = &self.latest else {
            return (None, None);
        };
        let Some(key) = snap.track_key() else {
            return (None, None);
        };
        let Some(bundle) = self.lyrics_cache.get(&key) else {
            return (None, None);
        };
        let offset = effective_lyric_offset_ms(cfg, self.is_headphone_output, Some(&key));
        // Positive offset delays lyrics (matches Bluetooth/headphone latency & LRC `[offset:]`).
        let pos_ms = snap
            .interpolated_position_ms(now_unix_ms)
            .saturating_sub(offset)
            .max(0);
        let hit = line_at(&bundle.lines, pos_ms);
        let (main, sub) = present(hit, cfg.lyric_translation);
        (main.map(ToString::to_string), sub.map(ToString::to_string))
    }

    pub fn to_activity(&self, cfg: &AppConfig, now_unix_ms: i64) -> Option<IslandActivity> {
        if !cfg.media_enabled {
            return None;
        }
        let snap = self.latest.as_ref()?;
        if snap.title.trim().is_empty() || snap.playback == MediaPlaybackState::Stopped {
            return None;
        }
        if cfg.ignore_browser_media && snap.is_browser_source() {
            return None;
        }
        let (lyric_main, lyric_sub) = if snap.playback == MediaPlaybackState::Playing {
            self.current_lyric_pair(cfg, now_unix_ms)
        } else {
            (None, None)
        };

        let title = lyric_main.clone().unwrap_or_else(|| snap.title.clone());
        let subtitle = lyric_sub.clone().or_else(|| {
            if snap.artist.is_empty() {
                None
            } else {
                Some(snap.artist.clone())
            }
        });

        let mut act = IslandActivity::new("media:now", "media", title);
        act.priority = if snap.playback == MediaPlaybackState::Playing {
            ActivityPriority::Normal
        } else {
            ActivityPriority::Low
        };
        act.glyph = if snap.playback == MediaPlaybackState::Playing {
            "\u{E8D6}".to_string()
        } else {
            "\u{E769}".to_string()
        };
        act.subtitle = subtitle;
        let accent_u32 = snap.cover.as_ref().map_or(0xFF38BDF8, |c| c.accent_argb);
        act.accent_color = Some(dland_core::annotation::Rgba::rgb(
            ((accent_u32 >> 16) & 0xFF) as u8,
            ((accent_u32 >> 8) & 0xFF) as u8,
            (accent_u32 & 0xFF) as u8,
        ));
        act.progress = snap.progress_ratio(now_unix_ms).map(f64::from);
        act.main_slot_weight = Some(if snap.playback == MediaPlaybackState::Playing {
            dland_core::activity::IslandSlotWeights::MEDIA_PLAYING
        } else {
            dland_core::activity::IslandSlotWeights::MEDIA_PAUSED
        });
        act.payload = dland_core::activity::ActivityPayload::Media {
            has_transport_controls: true,
            is_playing: snap.playback == MediaPlaybackState::Playing,
            lyric: lyric_main,
            lyric_sub,
            track_position_ms: Some(snap.interpolated_position_ms(now_unix_ms).max(0) as u64),
            track_duration_ms: (snap.duration_ms > 0).then_some(snap.duration_ms as u64),
            album_title: (!snap.album.is_empty()).then(|| snap.album.clone()),
            playback_rate: if snap.playback == MediaPlaybackState::Playing {
                1.0
            } else {
                0.0
            },
        };
        Some(act)
    }
}

/// Races the three AMLL TTML mirrors concurrently on bounded worker threads and accepts the
/// first valid non-empty TTML response without waiting for slower or timed-out mirrors.
#[cfg(any(windows, test))]
fn fetch_amll_ttml_racing<F>(song_id: u64, http_get: &Arc<F>) -> Vec<LyricLine>
where
    F: Fn(&str, i32) -> Result<String, String> + Send + Sync + 'static,
{
    let mirrors = [
        format!("https://amll-ttml-db.gbclstudio.cn/ncm-lyrics/{song_id}.ttml"),
        format!("https://cdn.jsdelivr.net/gh/amll-dev/amll-ttml-db@main/ncm-lyrics/{song_id}.ttml"),
        format!(
            "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/main/ncm-lyrics/{song_id}.ttml"
        ),
    ];

    let (tx, rx) = mpsc::channel::<Vec<LyricLine>>();
    let resolved = Arc::new(AtomicBool::new(false));

    for (idx, url) in mirrors.into_iter().enumerate() {
        let tx = tx.clone();
        let http_get = Arc::clone(http_get);
        let resolved = Arc::clone(&resolved);
        let _ = std::thread::Builder::new()
            .name(format!("dland-amll-{idx}"))
            .spawn(move || {
                if let Ok(body) = http_get(&url, 4_000)
                    && !resolved.load(Ordering::Acquire)
                    && body.trim_start().starts_with('<')
                {
                    let parsed = parse_ttml(&body);
                    if !parsed.is_empty() && !resolved.load(Ordering::Acquire) {
                        let _ = tx.send(parsed);
                    }
                }
            });
    }
    drop(tx);

    match rx.recv() {
        Ok(lines) => {
            resolved.store(true, Ordering::Release);
            lines
        }
        Err(_) => Vec::new(),
    }
}

/// Lazy NetEase LRC/YRC + Chinese `tlyric` fetcher — only runs when AMLL is empty or lacks
/// translations, and executes at most once per track fetch.
#[cfg(any(windows, test))]
fn fetch_ncm_lyrics_once<'a, F>(
    cache: &'a mut Option<Vec<LyricLine>>,
    ncm_id: Option<u64>,
    http_get: &Arc<F>,
) -> &'a [LyricLine]
where
    F: Fn(&str, i32) -> Result<String, String> + Send + Sync + 'static,
{
    cache.get_or_insert_with(|| {
        let Some(song_id) = ncm_id else {
            return Vec::new();
        };
        let lyr_url =
            format!("https://music.163.com/api/song/lyric?id={song_id}&lv=1&tv=1&yv=1&ytv=1");
        http_get(&lyr_url, 4_000)
            .ok()
            .map(|body| parse_ncm_lyric_json(&body))
            .unwrap_or_default()
    })
}

/// Fetches LRCLIB synced lyrics (`/api/get` with optional duration, falling back to `/api/search`)
/// while honoring a cooperative cancellation flag set when AMLL TTML wins first.
#[cfg(any(windows, test))]
fn fetch_lrclib_lines<F>(
    trimmed_title: &str,
    trimmed_artist: &str,
    duration_secs: i64,
    cancelled: &AtomicBool,
    http_get: &Arc<F>,
) -> Vec<LyricLine>
where
    F: Fn(&str, i32) -> Result<String, String> + Send + Sync + 'static,
{
    if cancelled.load(Ordering::Acquire) {
        return Vec::new();
    }
    let t_enc = url_encode_component(trimmed_title);
    let a_enc = url_encode_component(trimmed_artist);
    let mut url = format!("https://lrclib.net/api/get?track_name={t_enc}&artist_name={a_enc}");
    if duration_secs > 10 {
        url.push_str(&format!("&duration={duration_secs}"));
    }
    let mut lrclib_lines = match http_get(&url, 5_000) {
        Ok(body) if !cancelled.load(Ordering::Acquire) => parse_lrclib_json(&body),
        _ => Vec::new(),
    };
    if lrclib_lines.is_empty() && !cancelled.load(Ordering::Acquire) {
        let search_url = format!("https://lrclib.net/api/search?q={t_enc}%20{a_enc}");
        if let Ok(body) = http_get(&search_url, 5_000)
            && !cancelled.load(Ordering::Acquire)
        {
            lrclib_lines = parse_lrclib_json(&body);
        }
    }
    lrclib_lines
}

/// Cross-platform multi-source lyric fetcher parameterized by an HTTP GET transport so unit
/// tests can verify mirror racing, NetEase gating, and fallback priority deterministically.
#[cfg(any(windows, test))]
fn fetch_lyrics_with_transport<F>(
    track_key: String,
    title: &str,
    artist: &str,
    duration_secs: i64,
    use_amll: bool,
    use_lrclib: bool,
    http_get: F,
) -> LyricsBundle
where
    F: Fn(&str, i32) -> Result<String, String> + Send + Sync + 'static,
{
    let trimmed_title = title.trim();
    let trimmed_artist = artist.trim();
    if trimmed_title.is_empty() || (!use_amll && !use_lrclib) {
        return LyricsBundle {
            track_key,
            source: LyricSourceKind::None,
            lines: Vec::new(),
        };
    }

    let http_get = Arc::new(http_get);

    // Launch independent LRCLIB fetch concurrently with NetEase search + AMLL racing.
    let lrclib_cancelled = Arc::new(AtomicBool::new(false));
    let lrclib_rx = if use_lrclib {
        let (tx, rx) = mpsc::channel::<Vec<LyricLine>>();
        let title_owned = trimmed_title.to_string();
        let artist_owned = trimmed_artist.to_string();
        let cancelled = Arc::clone(&lrclib_cancelled);
        let http_get_lrclib = Arc::clone(&http_get);
        let _ = std::thread::Builder::new()
            .name("dland-lrclib".into())
            .spawn(move || {
                let lines = fetch_lrclib_lines(
                    &title_owned,
                    &artist_owned,
                    duration_secs,
                    &cancelled,
                    &http_get_lrclib,
                );
                let _ = tx.send(lines);
            });
        Some(rx)
    } else {
        None
    };

    // 1. Resolve NetEase track ID once when AMLL or translation enrichment is desired.
    let query = if trimmed_artist.is_empty() {
        trimmed_title.to_string()
    } else {
        format!("{trimmed_title} {trimmed_artist}")
    };
    let search_url = format!(
        "https://music.163.com/api/search/get/web?s={}&type=1&limit=3",
        url_encode_component(&query)
    );
    let ncm_id = http_get(&search_url, 4_000)
        .ok()
        .and_then(|body| parse_ncm_search_first_id(&body));

    // 2. Race all three AMLL TTML mirrors concurrently by NetEase song ID.
    let amll_lines = if use_amll && let Some(song_id) = ncm_id {
        fetch_amll_ttml_racing(song_id, &http_get)
    } else {
        Vec::new()
    };

    let mut ncm_lines_cache: Option<Vec<LyricLine>> = None;

    // 3. Return AMLL TTML immediately (enriched with NetEase MAD-gated translations only if missing)
    // without blocking on the background LRCLIB branch.
    if !amll_lines.is_empty() {
        lrclib_cancelled.store(true, Ordering::Release);
        let needs_tr = amll_lines
            .iter()
            .all(|l| l.translation.as_deref().unwrap_or("").trim().is_empty());
        let final_lines = if needs_tr {
            let ncm_lines = fetch_ncm_lyrics_once(&mut ncm_lines_cache, ncm_id, &http_get);
            if !ncm_lines.is_empty() {
                attach_aligned_translations(&amll_lines, ncm_lines).0
            } else {
                amll_lines
            }
        } else {
            amll_lines
        };
        return LyricsBundle {
            track_key,
            source: LyricSourceKind::AmllTtml,
            lines: final_lines,
        };
    }

    // 4. Receive concurrent LRCLIB result and enrich with NetEase MAD-gated translations when available.
    let lrclib_lines = lrclib_rx.and_then(|rx| rx.recv().ok()).unwrap_or_default();

    if !lrclib_lines.is_empty() {
        let ncm_lines = fetch_ncm_lyrics_once(&mut ncm_lines_cache, ncm_id, &http_get);
        if !ncm_lines.is_empty() {
            let (aligned, outcome) = attach_aligned_translations(&lrclib_lines, ncm_lines);
            let source = if outcome == TranslationAlignmentOutcome::Attached {
                LyricSourceKind::LrclibWithNetEaseTranslation
            } else {
                LyricSourceKind::Lrclib
            };
            return LyricsBundle {
                track_key,
                source,
                lines: aligned,
            };
        }
        return LyricsBundle {
            track_key,
            source: LyricSourceKind::Lrclib,
            lines: lrclib_lines,
        };
    }

    let _ = fetch_ncm_lyrics_once(&mut ncm_lines_cache, ncm_id, &http_get);
    let ncm_lines = ncm_lines_cache.take().unwrap_or_default();
    if !ncm_lines.is_empty() {
        return LyricsBundle {
            track_key,
            source: LyricSourceKind::NetEaseLrc,
            lines: ncm_lines,
        };
    }

    LyricsBundle {
        track_key,
        source: LyricSourceKind::None,
        lines: Vec::new(),
    }
}

/// Event dirty flags set by lightweight WinRT GSMTC callbacks and drained by `dland-gsmtc`.
#[cfg(any(windows, test))]
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
struct GsmtcDirtyFlags {
    session: bool,
    media_props: bool,
    playback_info: bool,
    timeline: bool,
}

#[cfg(any(windows, test))]
impl GsmtcDirtyFlags {
    const fn empty() -> Self {
        Self {
            session: false,
            media_props: false,
            playback_info: false,
            timeline: false,
        }
    }

    const fn all() -> Self {
        Self {
            session: true,
            media_props: true,
            playback_info: true,
            timeline: true,
        }
    }

    const fn session() -> Self {
        Self {
            session: true,
            media_props: false,
            playback_info: false,
            timeline: false,
        }
    }

    const fn media_props() -> Self {
        Self {
            session: false,
            media_props: true,
            playback_info: false,
            timeline: false,
        }
    }

    const fn playback_info() -> Self {
        Self {
            session: false,
            media_props: false,
            playback_info: true,
            timeline: false,
        }
    }

    const fn timeline() -> Self {
        Self {
            session: false,
            media_props: false,
            playback_info: false,
            timeline: true,
        }
    }

    const fn is_empty(self) -> bool {
        !(self.session || self.media_props || self.playback_info || self.timeline)
    }

    fn merge(&mut self, other: Self) {
        self.session |= other.session;
        self.media_props |= other.media_props;
        self.playback_info |= other.playback_info;
        self.timeline |= other.timeline;
    }

    fn take(&mut self) -> Self {
        let taken = *self;
        *self = Self::empty();
        taken
    }

    const fn needs_rebind_session(self) -> bool {
        self.session
    }

    const fn needs_media_properties(self) -> bool {
        self.session || self.media_props
    }
}

/// Drained unit of work handed from `GsmtcSignalState` to the worker loop.
#[cfg(any(windows, test))]
#[derive(Debug, Default, PartialEq, Eq)]
struct GsmtcWorkBatch {
    dirty: GsmtcDirtyFlags,
    commands: Vec<MediaCommand>,
}

/// Unified Condvar-guarded control and event state for the `dland-gsmtc` worker thread.
#[cfg(any(windows, test))]
#[derive(Debug)]
struct GsmtcSignalState {
    suspended: bool,
    shutdown: bool,
    dirty: GsmtcDirtyFlags,
    commands: VecDeque<MediaCommand>,
}

#[cfg(any(windows, test))]
impl GsmtcSignalState {
    fn new() -> Self {
        Self {
            suspended: false,
            shutdown: false,
            dirty: GsmtcDirtyFlags::all(),
            commands: VecDeque::new(),
        }
    }

    /// Updates suspension state. Returns `true` when the state changed and waiters should wake.
    fn set_suspended(&mut self, suspended: bool) -> bool {
        if self.suspended == suspended {
            return false;
        }
        self.suspended = suspended;
        if suspended {
            self.dirty = GsmtcDirtyFlags::empty();
            self.commands.clear();
        } else {
            self.dirty = GsmtcDirtyFlags::all();
        }
        true
    }

    fn mark_shutdown(&mut self) {
        self.shutdown = true;
    }

    /// Merges event dirty flags unless suspended or shutting down.
    /// Returns `true` when the worker thread should be notified.
    fn mark_dirty(&mut self, flags: GsmtcDirtyFlags) -> bool {
        if self.suspended || self.shutdown || flags.is_empty() {
            return false;
        }
        self.dirty.merge(flags);
        true
    }

    /// Enqueues a media transport command unless suspended or shutting down.
    /// Returns `true` when the worker thread should be notified.
    fn push_command(&mut self, cmd: MediaCommand) -> bool {
        if self.suspended || self.shutdown {
            return false;
        }
        self.commands.push_back(cmd);
        true
    }

    fn has_pending_work(&self) -> bool {
        self.shutdown || (!self.suspended && (!self.dirty.is_empty() || !self.commands.is_empty()))
    }

    fn take_work(&mut self) -> GsmtcWorkBatch {
        GsmtcWorkBatch {
            dirty: self.dirty.take(),
            commands: self.commands.drain(..).collect(),
        }
    }
}

/// Low-frequency exponential backoff (2s -> 4s -> 8s -> 15s) used only when the GSMTC
/// session manager cannot be acquired or becomes invalid.
#[cfg(any(windows, test))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct GsmtcRecoveryBackoff {
    current_secs: u64,
}

#[cfg(any(windows, test))]
impl GsmtcRecoveryBackoff {
    const INITIAL_SECS: u64 = 2;
    const MAX_SECS: u64 = 15;

    const fn new() -> Self {
        Self {
            current_secs: Self::INITIAL_SECS,
        }
    }

    fn next_delay(&mut self) -> Duration {
        let delay = Duration::from_secs(self.current_secs);
        self.current_secs = self.current_secs.saturating_mul(2).min(Self::MAX_SECS);
        delay
    }

    fn reset(&mut self) {
        self.current_secs = Self::INITIAL_SECS;
    }
}

/// Bounded retry scheduler for players (Spotify/Edge/NCM) that publish track titles before cover art.
#[cfg(any(windows, test))]
#[derive(Debug, Clone)]
struct GsmtcCoverRetry {
    cover_key: String,
    attempts: u8,
    next_retry_at: Option<Instant>,
}

#[cfg(any(windows, test))]
impl GsmtcCoverRetry {
    const MAX_ATTEMPTS: u8 = 5;
    const RETRY_DELAY: Duration = Duration::from_millis(350);

    fn new() -> Self {
        Self {
            cover_key: String::new(),
            attempts: 0,
            next_retry_at: None,
        }
    }

    /// Resets attempt counter and schedule if the track key changed.
    /// Returns `true` when the key changed (caller should discard any cached cover).
    fn sync_track_key(&mut self, key: &str) -> bool {
        if self.cover_key != key {
            self.cover_key.clear();
            self.cover_key.push_str(key);
            self.attempts = 0;
            self.next_retry_at = None;
            true
        } else {
            false
        }
    }

    const fn can_attempt(&self, has_cover: bool) -> bool {
        !has_cover && self.attempts < Self::MAX_ATTEMPTS
    }

    fn record_attempt(&mut self, got_cover: bool, now: Instant) {
        self.attempts = self.attempts.saturating_add(1);
        if got_cover || self.attempts >= Self::MAX_ATTEMPTS {
            self.next_retry_at = None;
        } else {
            self.next_retry_at = Some(now + Self::RETRY_DELAY);
        }
    }

    fn clear_schedule(&mut self) {
        self.next_retry_at = None;
    }

    fn clear_all(&mut self) {
        self.cover_key.clear();
        self.attempts = 0;
        self.next_retry_at = None;
    }

    fn remaining_wait(&self, now: Instant) -> Option<Duration> {
        let deadline = self.next_retry_at?;
        Some(deadline.saturating_duration_since(now))
    }

    fn is_due(&self, now: Instant) -> bool {
        self.next_retry_at.is_some_and(|deadline| now >= deadline)
    }
}

/// 40ms (25 Hz) cadence matching `SPECTRUM_INTERVAL_MS` in the island window.
#[cfg(any(windows, test))]
const LOOPBACK_FFT_INTERVAL: Duration = Duration::from_millis(40);
/// Short poll interval used only before the first `FFT_SIZE` samples arrive in a new session.
#[cfg(any(windows, test))]
const LOOPBACK_FIRST_FRAME_POLL_INTERVAL: Duration = Duration::from_millis(10);

/// Throttles WASAPI loopback FFT evaluation to the 25 Hz UI consumption cadence while preserving
/// zero first-frame latency as soon as `FFT_SIZE` samples are available.
#[cfg(any(windows, test))]
#[derive(Debug, Clone, Copy)]
struct LoopbackFftThrottle {
    interval: Duration,
    last_fft_at: Option<Instant>,
    has_new_samples: bool,
}

#[cfg(any(windows, test))]
impl LoopbackFftThrottle {
    const fn new(interval: Duration) -> Self {
        Self {
            interval,
            last_fft_at: None,
            has_new_samples: false,
        }
    }

    const fn with_default_interval() -> Self {
        Self::new(LOOPBACK_FFT_INTERVAL)
    }

    fn note_samples_received(&mut self) {
        self.has_new_samples = true;
    }

    fn should_compute(&self, now: Instant, buffered_samples: usize) -> bool {
        if buffered_samples < FFT_SIZE || !self.has_new_samples {
            return false;
        }
        match self.last_fft_at {
            None => true,
            Some(last) => now.saturating_duration_since(last) >= self.interval,
        }
    }

    fn mark_computed(&mut self, now: Instant) {
        self.last_fft_at = Some(now);
        self.has_new_samples = false;
    }

    fn next_wait_duration(&self, now: Instant) -> Duration {
        match self.last_fft_at {
            None => LOOPBACK_FIRST_FRAME_POLL_INTERVAL.min(self.interval),
            Some(last) => {
                let next_due = last + self.interval;
                let remaining = next_due.saturating_duration_since(now);
                if remaining.is_zero() {
                    self.interval
                } else {
                    remaining
                }
            }
        }
    }
}

#[cfg(any(windows, test))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum LoopbackSessionExit {
    /// Normal deactivation (`loopback_active == false`) or runtime shutdown.
    Deactivated,
    /// Device invalidation, capture error, or `rebind_epoch` change while still active.
    NeedsRebind,
}

#[cfg(any(windows, test))]
fn set_loopback_active_flag(loopback_active: &(Mutex<bool>, Condvar), active: bool) -> bool {
    let (lock, cvar) = loopback_active;
    if let Ok(mut guard) = lock.lock()
        && *guard != active
    {
        *guard = active;
        cvar.notify_all();
        return true;
    }
    false
}

#[cfg(any(windows, test))]
fn apply_runtime_suspended(
    gsmtc_signal: &(Mutex<GsmtcSignalState>, Condvar),
    loopback_active: &(Mutex<bool>, Condvar),
    suspended: bool,
) {
    let (lock, cvar) = gsmtc_signal;
    if let Ok(mut guard) = lock.lock()
        && guard.set_suspended(suspended)
    {
        cvar.notify_one();
    }
    if suspended {
        set_loopback_active_flag(loopback_active, false);
    }
}

/// Interruptible wait on `loopback_active`'s `Condvar` until `duration` elapses or the session is
/// deactivated, shut down, or asked to rebind. Returns `true` when still active and eligible to
/// continue capturing.
#[cfg(any(windows, test))]
fn wait_loopback_interruptible(
    shutdown: &AtomicBool,
    loopback_active: &(Mutex<bool>, Condvar),
    rebind_check: Option<(&AtomicU64, u64)>,
    duration: Duration,
) -> bool {
    let epoch_unchanged =
        || rebind_check.is_none_or(|(epoch, start)| epoch.load(Ordering::SeqCst) == start);
    if duration.is_zero() {
        return !shutdown.load(Ordering::Relaxed)
            && epoch_unchanged()
            && loopback_active.0.lock().map(|g| *g).unwrap_or(false);
    }
    let (lock, cvar) = loopback_active;
    let Ok(mut guard) = lock.lock() else {
        return false;
    };
    let deadline = Instant::now() + duration;
    while *guard && !shutdown.load(Ordering::Relaxed) && epoch_unchanged() {
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            break;
        }
        let Ok((next, timeout)) = cvar.wait_timeout(guard, remaining) else {
            return false;
        };
        guard = next;
        if timeout.timed_out() {
            break;
        }
    }
    *guard && !shutdown.load(Ordering::Relaxed) && epoch_unchanged()
}

/// Cached track metadata reused across `PlaybackInfoChanged` and `TimelinePropertiesChanged`
/// events so `TryGetMediaPropertiesAsync` is skipped during steady-state playback.
#[cfg(windows)]
#[derive(Debug, Clone)]
struct CachedMediaMetadata {
    title: String,
    artist: String,
    album: String,
    source_app_id: String,
    cover: Option<Arc<MediaCoverImage>>,
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
    use std::sync::{Arc, Condvar, Mutex};
    use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

    use windows::Foundation::TypedEventHandler;
    use windows::Media::Control::{
        CurrentSessionChangedEventArgs, GlobalSystemMediaTransportControlsSession,
        GlobalSystemMediaTransportControlsSessionManager,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus, MediaPropertiesChangedEventArgs,
        PlaybackInfoChangedEventArgs, TimelinePropertiesChangedEventArgs,
    };
    use windows::Storage::Streams::{DataReader, InputStreamOptions};
    use windows::Win32::Media::Audio::{
        AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, IAudioCaptureClient, IAudioClient,
        IMMDeviceEnumerator, MMDeviceEnumerator, WAVEFORMATEX, eConsole, eRender,
    };
    use windows::Win32::System::Com::{
        CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoTaskMemFree,
        CoUninitialize,
    };
    use windows::Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize};

    use super::{
        CachedMediaMetadata, FFT_SIZE, GsmtcCoverRetry, GsmtcDirtyFlags, GsmtcRecoveryBackoff,
        GsmtcSignalState, LoopbackFftThrottle, LoopbackSessionExit, LyricsBundle, MediaCommand,
        MediaCoverImage, MediaPlaybackState, MediaSnapshot, PcmSampleEncoding, SPECTRUM_BARS,
        SpectrumFftPlan, apply_runtime_suspended, build_cover_thumbnail, decode_pcm_frames_to_mono,
        fetch_lyrics_with_transport, option_snapshot_visual_eq, set_loopback_active_flag,
        wait_loopback_interruptible,
    };
    use crate::http::win32::http_get_text;

    const WAVE_FORMAT_PCM: u16 = 1;
    const WAVE_FORMAT_IEEE_FLOAT: u16 = 3;
    const WAVE_FORMAT_EXTENSIBLE: u16 = 0xFFFE;
    const KSDATAFORMAT_SUBTYPE_PCM: [u8; 16] = [
        0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B,
        0x71,
    ];
    const KSDATAFORMAT_SUBTYPE_IEEE_FLOAT: [u8; 16] = [
        0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B,
        0x71,
    ];

    pub struct MediaRuntime {
        shutdown: Arc<AtomicBool>,
        gsmtc_signal: Arc<(Mutex<GsmtcSignalState>, Condvar)>,
        loopback_active: Arc<(Mutex<bool>, Condvar)>,
        rebind_epoch: Arc<AtomicU64>,
        latest_snapshot: Arc<Mutex<Option<Option<MediaSnapshot>>>>,
        latest_bars: Arc<Mutex<Option<[f32; SPECTRUM_BARS]>>>,
        gsmtc_thread: Option<std::thread::JoinHandle<()>>,
        wasapi_thread: Option<std::thread::JoinHandle<()>>,
    }

    impl MediaRuntime {
        pub fn start() -> Self {
            let shutdown = Arc::new(AtomicBool::new(false));
            let gsmtc_signal = Arc::new((Mutex::new(GsmtcSignalState::new()), Condvar::new()));
            let loopback_active = Arc::new((Mutex::new(false), Condvar::new()));
            let rebind_epoch = Arc::new(AtomicU64::new(0));
            let latest_snapshot = Arc::new(Mutex::new(None));
            let latest_bars = Arc::new(Mutex::new(None));

            let sig = Arc::clone(&gsmtc_signal);
            let snap_slot = Arc::clone(&latest_snapshot);
            let gsmtc_thread = std::thread::Builder::new()
                .name("dland-gsmtc".into())
                .spawn(move || gsmtc_worker_loop(sig, snap_slot))
                .ok();

            let s2 = Arc::clone(&shutdown);
            let lb_state = Arc::clone(&loopback_active);
            let ep = Arc::clone(&rebind_epoch);
            let bars_slot = Arc::clone(&latest_bars);
            let wasapi_thread = std::thread::Builder::new()
                .name("dland-wasapi-fft".into())
                .spawn(move || wasapi_loopback_worker(s2, lb_state, ep, bars_slot))
                .ok();

            Self {
                shutdown,
                gsmtc_signal,
                loopback_active,
                rebind_epoch,
                latest_snapshot,
                latest_bars,
                gsmtc_thread,
                wasapi_thread,
            }
        }

        pub fn send_command(&self, cmd: MediaCommand) {
            let (lock, cvar) = &*self.gsmtc_signal;
            if let Ok(mut guard) = lock.lock()
                && guard.push_command(cmd)
            {
                cvar.notify_one();
            }
        }

        pub fn set_suspended(&self, suspended: bool) {
            apply_runtime_suspended(&self.gsmtc_signal, &self.loopback_active, suspended);
        }

        pub fn notify_audio_device_changed(&self) {
            self.rebind_epoch.fetch_add(1, Ordering::SeqCst);
            let (lock, cvar) = &*self.loopback_active;
            if let Ok(_guard) = lock.lock() {
                cvar.notify_all();
            }
        }

        pub fn set_loopback_active(&self, active: bool) {
            set_loopback_active_flag(&self.loopback_active, active);
        }

        pub fn take_latest_snapshot(&self) -> Option<Option<MediaSnapshot>> {
            self.latest_snapshot.lock().ok()?.take()
        }

        pub fn take_spectrum_bars(&self) -> Option<[f32; SPECTRUM_BARS]> {
            self.latest_bars.lock().ok()?.take()
        }

        fn signal_shutdown(&self) {
            self.shutdown.store(true, Ordering::SeqCst);
            let (gsmtc_lock, gsmtc_cvar) = &*self.gsmtc_signal;
            if let Ok(mut guard) = gsmtc_lock.lock() {
                guard.mark_shutdown();
                gsmtc_cvar.notify_all();
            }
            let (lock, cvar) = &*self.loopback_active;
            if let Ok(mut guard) = lock.lock() {
                *guard = false;
                cvar.notify_all();
            }
        }

        pub fn stop(mut self) {
            self.signal_shutdown();
            if let Some(h) = self.wasapi_thread.take() {
                let _ = h.join();
            }
            if let Some(h) = self.gsmtc_thread.take() {
                let _ = h.join();
            }
        }
    }

    impl Drop for MediaRuntime {
        fn drop(&mut self) {
            self.signal_shutdown();
        }
    }

    struct RoInitGuard(bool);

    impl Drop for RoInitGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe {
                    RoUninitialize();
                }
            }
        }
    }

    struct CoInitGuard(bool);

    impl Drop for CoInitGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe {
                    CoUninitialize();
                }
            }
        }
    }

    fn now_unix_ms() -> i64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_or(0, |d| d.as_millis() as i64)
    }

    fn notify_dirty(signal: &Arc<(Mutex<GsmtcSignalState>, Condvar)>, flags: GsmtcDirtyFlags) {
        let (lock, cvar) = &**signal;
        if let Ok(mut guard) = lock.lock()
            && guard.mark_dirty(flags)
        {
            cvar.notify_one();
        }
    }

    struct ManagerSubscription {
        mgr: GlobalSystemMediaTransportControlsSessionManager,
        current_session_token: Option<i64>,
    }

    impl ManagerSubscription {
        fn acquire(signal: &Arc<(Mutex<GsmtcSignalState>, Condvar)>) -> Option<Self> {
            let mgr = GlobalSystemMediaTransportControlsSessionManager::RequestAsync()
                .ok()
                .and_then(|op| op.join().ok())?;
            let sig = Arc::clone(signal);
            let handler = TypedEventHandler::<
                GlobalSystemMediaTransportControlsSessionManager,
                CurrentSessionChangedEventArgs,
            >::new(move |_sender, _args| {
                notify_dirty(&sig, GsmtcDirtyFlags::session());
                Ok(())
            });
            let token = mgr.CurrentSessionChanged(&handler).ok()?;
            Some(Self {
                mgr,
                current_session_token: Some(token),
            })
        }
    }

    impl Drop for ManagerSubscription {
        fn drop(&mut self) {
            if let Some(token) = self.current_session_token.take() {
                let _ = self.mgr.RemoveCurrentSessionChanged(token);
            }
        }
    }

    struct SessionSubscription {
        session: GlobalSystemMediaTransportControlsSession,
        media_props_token: Option<i64>,
        playback_info_token: Option<i64>,
        timeline_token: Option<i64>,
    }

    impl SessionSubscription {
        fn attach(
            session: GlobalSystemMediaTransportControlsSession,
            signal: &Arc<(Mutex<GsmtcSignalState>, Condvar)>,
        ) -> Self {
            let sig_props = Arc::clone(signal);
            let props_handler = TypedEventHandler::<
                GlobalSystemMediaTransportControlsSession,
                MediaPropertiesChangedEventArgs,
            >::new(move |_sender, _args| {
                notify_dirty(&sig_props, GsmtcDirtyFlags::media_props());
                Ok(())
            });
            let media_props_token = session.MediaPropertiesChanged(&props_handler).ok();

            let sig_playback = Arc::clone(signal);
            let playback_handler = TypedEventHandler::<
                GlobalSystemMediaTransportControlsSession,
                PlaybackInfoChangedEventArgs,
            >::new(move |_sender, _args| {
                notify_dirty(&sig_playback, GsmtcDirtyFlags::playback_info());
                Ok(())
            });
            let playback_info_token = session.PlaybackInfoChanged(&playback_handler).ok();

            let sig_timeline = Arc::clone(signal);
            let timeline_handler = TypedEventHandler::<
                GlobalSystemMediaTransportControlsSession,
                TimelinePropertiesChangedEventArgs,
            >::new(move |_sender, _args| {
                notify_dirty(&sig_timeline, GsmtcDirtyFlags::timeline());
                Ok(())
            });
            let timeline_token = session.TimelinePropertiesChanged(&timeline_handler).ok();

            Self {
                session,
                media_props_token,
                playback_info_token,
                timeline_token,
            }
        }
    }

    impl Drop for SessionSubscription {
        fn drop(&mut self) {
            if let Some(token) = self.media_props_token.take() {
                let _ = self.session.RemoveMediaPropertiesChanged(token);
            }
            if let Some(token) = self.playback_info_token.take() {
                let _ = self.session.RemovePlaybackInfoChanged(token);
            }
            if let Some(token) = self.timeline_token.take() {
                let _ = self.session.RemoveTimelinePropertiesChanged(token);
            }
        }
    }

    fn dispatch_media_cmd(
        mgr: &GlobalSystemMediaTransportControlsSessionManager,
        cmd: MediaCommand,
    ) {
        if let Ok(session) = mgr.GetCurrentSession() {
            match cmd {
                MediaCommand::PlayPause => {
                    let _ = session.TryTogglePlayPauseAsync().and_then(|op| op.join());
                }
                MediaCommand::Next => {
                    let _ = session.TrySkipNextAsync().and_then(|op| op.join());
                }
                MediaCommand::Previous => {
                    let _ = session.TrySkipPreviousAsync().and_then(|op| op.join());
                }
            }
        }
    }

    fn gsmtc_worker_loop(
        signal: Arc<(Mutex<GsmtcSignalState>, Condvar)>,
        out_slot: Arc<Mutex<Option<Option<MediaSnapshot>>>>,
    ) {
        let ro_ok = unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_ok();
        let _ro = RoInitGuard(ro_ok);

        let mut mgr_sub: Option<ManagerSubscription> = None;
        let mut session_sub: Option<SessionSubscription> = None;
        let mut cached_meta: Option<CachedMediaMetadata> = None;
        let mut cover_retry = GsmtcCoverRetry::new();
        let mut recovery_backoff = GsmtcRecoveryBackoff::new();
        let mut last_published: Option<Option<MediaSnapshot>> = None;

        loop {
            let (batch, cover_retry_due) = {
                let (lock, cvar) = &*signal;
                let Ok(mut guard) = lock.lock() else {
                    break;
                };

                if guard.shutdown {
                    break;
                }

                if guard.suspended {
                    // Release mutex before unregistering WinRT callbacks to avoid callback deadlock.
                    drop(guard);
                    session_sub = None;
                    mgr_sub = None;
                    cached_meta = None;
                    cover_retry.clear_all();
                    recovery_backoff.reset();
                    last_published = None;

                    let Ok(mut guard) = lock.lock() else {
                        break;
                    };
                    while guard.suspended && !guard.shutdown {
                        guard = match cvar.wait(guard) {
                            Ok(g) => g,
                            Err(_) => return,
                        };
                    }
                    if guard.shutdown {
                        break;
                    }
                    (guard.take_work(), false)
                } else {
                    let now = Instant::now();
                    let due = mgr_sub.is_some() && session_sub.is_some() && cover_retry.is_due(now);
                    if guard.has_pending_work() || mgr_sub.is_none() || due {
                        (guard.take_work(), due)
                    } else if let Some(wait_dur) = cover_retry.remaining_wait(now) {
                        let (g, _) = match cvar.wait_timeout(guard, wait_dur) {
                            Ok(res) => res,
                            Err(_) => return,
                        };
                        guard = g;
                        if guard.shutdown {
                            break;
                        }
                        if guard.suspended {
                            continue;
                        }
                        let due_after = mgr_sub.is_some()
                            && session_sub.is_some()
                            && cover_retry.is_due(Instant::now());
                        (guard.take_work(), due_after)
                    } else {
                        while !guard.has_pending_work() && !guard.suspended {
                            guard = match cvar.wait(guard) {
                                Ok(g) => g,
                                Err(_) => return,
                            };
                        }
                        if guard.shutdown {
                            break;
                        }
                        if guard.suspended {
                            continue;
                        }
                        (guard.take_work(), false)
                    }
                }
            };

            let mut freshly_acquired = false;
            if mgr_sub.is_none() {
                if let Some(sub) = ManagerSubscription::acquire(&signal) {
                    mgr_sub = Some(sub);
                    recovery_backoff.reset();
                    freshly_acquired = true;
                } else {
                    let delay = recovery_backoff.next_delay();
                    let (lock, cvar) = &*signal;
                    let Ok(guard) = lock.lock() else {
                        break;
                    };
                    if !guard.shutdown && !guard.suspended {
                        let _ = cvar.wait_timeout(guard, delay);
                    }
                    continue;
                }
            }

            let Some(mgr_ref) = mgr_sub.as_ref() else {
                continue;
            };

            for cmd in batch.commands {
                dispatch_media_cmd(&mgr_ref.mgr, cmd);
            }

            let mut dirty = batch.dirty;
            if freshly_acquired {
                dirty = GsmtcDirtyFlags::all();
            } else if cover_retry_due {
                dirty.media_props = true;
            }

            if dirty.is_empty() {
                continue;
            }

            if dirty.needs_rebind_session() {
                session_sub = None;
                cached_meta = None;
                cover_retry.clear_schedule();
                if let Ok(session) = mgr_ref.mgr.GetCurrentSession() {
                    session_sub = Some(SessionSubscription::attach(session, &signal));
                }
            }

            let snap_res = if let Some(sub) = session_sub.as_ref() {
                let fetch_props = dirty.needs_media_properties() || cached_meta.is_none();
                read_bound_session(
                    &sub.session,
                    fetch_props,
                    &mut cached_meta,
                    &mut cover_retry,
                )
            } else {
                cover_retry.clear_all();
                Ok(None)
            };

            match snap_res {
                Ok(snap) => {
                    let changed = match &last_published {
                        Some(prev) => !option_snapshot_visual_eq(prev.as_ref(), snap.as_ref()),
                        None => true,
                    };
                    if changed && let Ok(mut guard) = out_slot.lock() {
                        last_published = Some(snap.clone());
                        *guard = Some(snap);
                    }
                }
                Err(()) => {
                    // Session manager went stale; unregister all tokens first, then recover with backoff.
                    session_sub = None;
                    mgr_sub = None;
                    cached_meta = None;
                    cover_retry.clear_all();
                    if !matches!(last_published, Some(None))
                        && let Ok(mut guard) = out_slot.lock()
                    {
                        last_published = Some(None);
                        *guard = Some(None);
                    }
                }
            }
        }

        // Explicitly release WinRT event tokens before `_ro` calls `RoUninitialize`.
        drop(session_sub);
        drop(mgr_sub);
    }

    fn read_bound_session(
        session: &GlobalSystemMediaTransportControlsSession,
        fetch_media_properties: bool,
        cached_meta: &mut Option<CachedMediaMetadata>,
        cover_retry: &mut GsmtcCoverRetry,
    ) -> Result<Option<MediaSnapshot>, ()> {
        let Ok(info) = session.GetPlaybackInfo() else {
            return Err(());
        };
        let Ok(status) = info.PlaybackStatus() else {
            return Ok(None);
        };
        let playback = match status {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing => {
                MediaPlaybackState::Playing
            }
            GlobalSystemMediaTransportControlsSessionPlaybackStatus::Paused => {
                MediaPlaybackState::Paused
            }
            _ => MediaPlaybackState::Stopped,
        };

        if fetch_media_properties || cached_meta.is_none() {
            let Ok(props) = session
                .TryGetMediaPropertiesAsync()
                .and_then(|op| op.join())
            else {
                cover_retry.record_attempt(false, Instant::now());
                return Ok(None);
            };
            let title = props.Title().map(|s| s.to_string()).unwrap_or_default();
            let artist = props.Artist().map(|s| s.to_string()).unwrap_or_default();
            let album = props
                .AlbumTitle()
                .map(|s| s.to_string())
                .unwrap_or_default();
            let source_app_id = session
                .SourceAppUserModelId()
                .map(|s| s.to_string())
                .unwrap_or_default();

            let cover_key = format!("{source_app_id}|{title}|{artist}|{album}");
            let track_changed = cover_retry.sync_track_key(&cover_key);
            let mut cover = if track_changed {
                None
            } else {
                cached_meta.as_ref().and_then(|m| m.cover.clone())
            };

            // Retry late-arriving thumbnails (Spotify/Edge/NCM often publish title before cover).
            if cover_retry.can_attempt(cover.is_some()) {
                cover = props
                    .Thumbnail()
                    .ok()
                    .and_then(|thumb| decode_thumbnail_stream(&thumb))
                    .map(Arc::new);
                cover_retry.record_attempt(cover.is_some(), Instant::now());
            }

            *cached_meta = Some(CachedMediaMetadata {
                title,
                artist,
                album,
                source_app_id,
                cover,
            });
        }

        let Some(meta) = cached_meta.as_ref() else {
            return Ok(None);
        };

        let (position_ms, duration_ms) = session
            .GetTimelineProperties()
            .ok()
            .map(|tl| {
                let pos = tl.Position().map(|ts| ts.Duration / 10_000).unwrap_or(0);
                let end = tl.EndTime().map(|ts| ts.Duration / 10_000).unwrap_or(0);
                (pos.max(0), end.max(0))
            })
            .unwrap_or((0, 0));

        Ok(Some(MediaSnapshot {
            title: meta.title.clone(),
            artist: meta.artist.clone(),
            album: meta.album.clone(),
            source_app_id: meta.source_app_id.clone(),
            playback,
            position_ms,
            duration_ms,
            captured_unix_ms: now_unix_ms(),
            cover: meta.cover.clone(),
        }))
    }

    fn decode_thumbnail_stream(
        thumb: &windows::Storage::Streams::IRandomAccessStreamReference,
    ) -> Option<MediaCoverImage> {
        let stream = thumb.OpenReadAsync().ok()?.join().ok()?;
        let size = stream.Size().ok()?;
        if size == 0 || size > 4 * 1024 * 1024 {
            return None;
        }
        let reader = DataReader::CreateDataReader(&stream).ok()?;
        let _ = reader.SetInputStreamOptions(InputStreamOptions::ReadAhead);
        let loaded = reader.LoadAsync(size as u32).ok()?.join().ok()? as usize;
        if loaded == 0 {
            return None;
        }
        let mut bytes = vec![0u8; loaded];
        reader.ReadBytes(&mut bytes).ok()?;
        let (w, h, bgra) = dland_capture::export::win32::decode_image_wic(&bytes).ok()?;
        build_cover_thumbnail(w, h, &bgra, 96)
    }

    /// Resolves exact PCM sample encoding from `WAVEFORMATEX` / `WAVEFORMATEXTENSIBLE::SubFormat`.
    unsafe fn resolve_wave_encoding(fmt_ptr: *const WAVEFORMATEX) -> Option<PcmSampleEncoding> {
        let fmt = unsafe { *fmt_ptr };
        let bits = fmt.wBitsPerSample;
        match fmt.wFormatTag {
            WAVE_FORMAT_IEEE_FLOAT if bits == 32 => Some(PcmSampleEncoding::Float32),
            WAVE_FORMAT_PCM => match bits {
                16 => Some(PcmSampleEncoding::Int16),
                24 => Some(PcmSampleEncoding::Int24),
                32 => Some(PcmSampleEncoding::Int32),
                _ => None,
            },
            WAVE_FORMAT_EXTENSIBLE if fmt.cbSize >= 22 => {
                // `WAVEFORMATEXTENSIBLE`: WAVEFORMATEX (18 bytes) + wValidBitsPerSample (2) + dwChannelMask (4) = offset 24 -> SubFormat GUID (16 bytes).
                let raw = unsafe { std::slice::from_raw_parts(fmt_ptr.cast::<u8>(), 40) };
                let sub = &raw[24..40];
                if sub == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && bits == 32 {
                    Some(PcmSampleEncoding::Float32)
                } else if sub == KSDATAFORMAT_SUBTYPE_PCM {
                    match bits {
                        16 => Some(PcmSampleEncoding::Int16),
                        24 => Some(PcmSampleEncoding::Int24),
                        32 => Some(PcmSampleEncoding::Int32),
                        _ => None,
                    }
                } else {
                    None
                }
            }
            _ => None,
        }
    }

    /// Playback-only WASAPI Loopback worker: sleeps on Condvar at 0% CPU when not playing.
    fn wasapi_loopback_worker(
        shutdown: Arc<AtomicBool>,
        loopback_active: Arc<(Mutex<bool>, Condvar)>,
        rebind_epoch: Arc<AtomicU64>,
        out_bars: Arc<Mutex<Option<[f32; SPECTRUM_BARS]>>>,
    ) {
        let co_ok = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok();
        let _co = CoInitGuard(co_ok);

        while !shutdown.load(Ordering::Relaxed) {
            {
                let (lock, cvar) = &*loopback_active;
                let Ok(mut guard) = lock.lock() else {
                    break;
                };
                while !*guard && !shutdown.load(Ordering::Relaxed) {
                    let Ok(next) = cvar.wait(guard) else {
                        return;
                    };
                    guard = next;
                }
            }
            if shutdown.load(Ordering::Relaxed) {
                break;
            }
            let exit = run_loopback_session(&shutdown, &loopback_active, &rebind_epoch, &out_bars);
            // Brief cool-down only when rebinding after device change or invalidation while active.
            if exit == LoopbackSessionExit::NeedsRebind && !shutdown.load(Ordering::Relaxed) {
                let _ = wait_loopback_interruptible(
                    &shutdown,
                    &loopback_active,
                    None,
                    Duration::from_millis(200),
                );
            }
        }
    }

    fn run_loopback_session(
        shutdown: &AtomicBool,
        loopback_active: &(Mutex<bool>, Condvar),
        rebind_epoch: &AtomicU64,
        out_bars: &Mutex<Option<[f32; SPECTRUM_BARS]>>,
    ) -> LoopbackSessionExit {
        let start_epoch = rebind_epoch.load(Ordering::SeqCst);
        let enumerator: IMMDeviceEnumerator =
            match unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) } {
                Ok(e) => e,
                Err(_) => return LoopbackSessionExit::NeedsRebind,
            };
        let device = match unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) } {
            Ok(d) => d,
            Err(_) => return LoopbackSessionExit::NeedsRebind,
        };
        let client: IAudioClient = match unsafe { device.Activate(CLSCTX_ALL, None) } {
            Ok(c) => c,
            Err(_) => return LoopbackSessionExit::NeedsRebind,
        };
        let fmt_ptr: *mut WAVEFORMATEX = match unsafe { client.GetMixFormat() } {
            Ok(p) if !p.is_null() => p,
            _ => return LoopbackSessionExit::NeedsRebind,
        };

        struct CoMemGuard(*mut WAVEFORMATEX);
        impl Drop for CoMemGuard {
            fn drop(&mut self) {
                if !self.0.is_null() {
                    unsafe { CoTaskMemFree(Some(self.0.cast())) };
                }
            }
        }
        let _fmt_guard = CoMemGuard(fmt_ptr);
        let fmt = unsafe { *fmt_ptr };
        let Some(encoding) = (unsafe { resolve_wave_encoding(fmt_ptr) }) else {
            return LoopbackSessionExit::NeedsRebind;
        };
        let channels = fmt.nChannels.max(1) as usize;
        let sample_rate = fmt.nSamplesPerSec.max(8_000);
        let fft_plan = SpectrumFftPlan::new(sample_rate);
        let bytes_per_sample = match encoding {
            PcmSampleEncoding::Int16 => 2usize,
            PcmSampleEncoding::Int24 => 3usize,
            PcmSampleEncoding::Int32 | PcmSampleEncoding::Float32 => 4usize,
        };

        // 100ms buffer duration in 100-ns units to absorb scheduling jitter under the 40ms cadence.
        if unsafe {
            client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK,
                1_000_000,
                0,
                fmt_ptr,
                None,
            )
        }
        .is_err()
        {
            return LoopbackSessionExit::NeedsRebind;
        }

        let capture: IAudioCaptureClient = match unsafe { client.GetService() } {
            Ok(c) => c,
            Err(_) => return LoopbackSessionExit::NeedsRebind,
        };
        if unsafe { client.Start() }.is_err() {
            return LoopbackSessionExit::NeedsRebind;
        }

        let mut ring = Vec::with_capacity(FFT_SIZE * 2);
        let mut throttle = LoopbackFftThrottle::with_default_interval();
        let mut exit_reason = LoopbackSessionExit::Deactivated;

        'capture_loop: while !shutdown.load(Ordering::Relaxed) {
            if rebind_epoch.load(Ordering::SeqCst) != start_epoch {
                exit_reason = LoopbackSessionExit::NeedsRebind;
                break;
            }
            let still_active = loopback_active.0.lock().map(|g| *g).unwrap_or(false);
            if !still_active {
                exit_reason = LoopbackSessionExit::Deactivated;
                break;
            }

            // Break immediately on AUDCLNT_E_DEVICE_INVALIDATED or any capture error so we rebind.
            let Ok(mut packet_frames) = (unsafe { capture.GetNextPacketSize() }) else {
                exit_reason = LoopbackSessionExit::NeedsRebind;
                break;
            };

            while packet_frames > 0 {
                let mut data_ptr: *mut u8 = std::ptr::null_mut();
                let mut frames_read = 0u32;
                let mut flags = 0u32;
                let hr = unsafe {
                    capture.GetBuffer(&mut data_ptr, &mut frames_read, &mut flags, None, None)
                };
                if hr.is_err() {
                    exit_reason = LoopbackSessionExit::NeedsRebind;
                    break 'capture_loop;
                }

                let is_silent = (flags & 0x2) != 0; // AUDCLNT_BUFFERFLAGS_SILENT
                if is_silent || data_ptr.is_null() {
                    ring.resize(ring.len() + frames_read as usize, 0.0);
                } else {
                    let byte_len = (frames_read as usize)
                        .saturating_mul(channels)
                        .saturating_mul(bytes_per_sample);
                    let bytes = unsafe { std::slice::from_raw_parts(data_ptr, byte_len) };
                    decode_pcm_frames_to_mono(
                        &mut ring,
                        bytes,
                        frames_read as usize,
                        channels,
                        encoding,
                    );
                }
                if frames_read > 0 {
                    throttle.note_samples_received();
                }

                if unsafe { capture.ReleaseBuffer(frames_read) }.is_err() {
                    exit_reason = LoopbackSessionExit::NeedsRebind;
                    break 'capture_loop;
                }
                match unsafe { capture.GetNextPacketSize() } {
                    Ok(next) => packet_frames = next,
                    Err(_) => {
                        exit_reason = LoopbackSessionExit::NeedsRebind;
                        break 'capture_loop;
                    }
                }
            }

            if ring.len() > FFT_SIZE * 2 {
                ring.drain(..ring.len() - FFT_SIZE);
            }

            let now = Instant::now();
            if throttle.should_compute(now, ring.len()) {
                let start = ring.len() - FFT_SIZE;
                let bars = fft_plan.compute_bars(&ring[start..]);
                if let Ok(mut guard) = out_bars.lock() {
                    *guard = Some(bars);
                }
                throttle.mark_computed(now);
            }

            let wait_for = throttle.next_wait_duration(Instant::now());
            if !wait_loopback_interruptible(
                shutdown,
                loopback_active,
                Some((rebind_epoch, start_epoch)),
                wait_for,
            ) {
                exit_reason = if shutdown.load(Ordering::Relaxed)
                    || !loopback_active.0.lock().map(|g| *g).unwrap_or(false)
                {
                    LoopbackSessionExit::Deactivated
                } else {
                    LoopbackSessionExit::NeedsRebind
                };
                break;
            }
        }

        let _ = unsafe { client.Stop() };
        exit_reason
    }

    /// Opt-in multi-source lyric fetcher (AMLL TTML + NetEase LRC/tlyric + LRCLIB with MAD-gated translation alignment).
    pub fn fetch_lyrics_blocking(
        track_key: String,
        title: &str,
        artist: &str,
        duration_secs: i64,
        use_amll: bool,
        use_lrclib: bool,
    ) -> LyricsBundle {
        fetch_lyrics_with_transport(
            track_key,
            title,
            artist,
            duration_secs,
            use_amll,
            use_lrclib,
            http_get_text,
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fft_1024_detects_1khz_sine_peak_and_silence() {
        let sr = 48_000u32;
        let silence = vec![0.0f32; FFT_SIZE];
        let silent_bars = compute_spectrum_bars_1024(&silence, sr);
        assert!(silent_bars.iter().all(|&b| b < 0.01));

        // Generate 1 kHz pure sine wave.
        let mut sine = vec![0.0f32; FFT_SIZE];
        for (i, sample) in sine.iter_mut().enumerate() {
            let t = i as f32 / sr as f32;
            *sample = (2.0 * PI * 1_000.0 * t).sin();
        }
        let bars = compute_spectrum_bars_1024(&sine, sr);
        let (peak_idx, &peak_val) = bars
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.partial_cmp(b.1).unwrap())
            .unwrap();
        // Band 4 (~875 Hz .. ~1750 Hz) should strongly peak for a 1 kHz tone.
        assert!(
            (3..=5).contains(&peak_idx),
            "expected peak near band 4, got band {peak_idx} with bars={bars:?}"
        );
        assert!(peak_val > 0.65, "expected strong peak, got {peak_val}");
        assert!(bars[0] < 0.25 && bars[7] < 0.25);
    }

    /// Reference implementation matching the pre-optimization `compute_spectrum_bars_1024`
    /// formula bit-for-bit, used to verify `SpectrumFftPlan` numerical equivalence.
    fn reference_compute_spectrum_bars_1024(
        samples: &[f32],
        sample_rate_hz: u32,
    ) -> [f32; SPECTRUM_BARS] {
        if samples.is_empty() || sample_rate_hz == 0 {
            return [0.0; SPECTRUM_BARS];
        }
        let mut re = [0.0f32; FFT_SIZE];
        let mut im = [0.0f32; FFT_SIZE];
        let take = samples.len().min(FFT_SIZE);
        let offset = samples.len() - take;
        let denom = (FFT_SIZE - 1) as f32;
        for i in 0..take {
            let s = samples[offset + i];
            let clamped = if s.is_finite() {
                s.clamp(-2.0, 2.0)
            } else {
                0.0
            };
            let window = 0.5 * (1.0 - (2.0 * PI * (i as f32) / denom).cos());
            re[i] = clamped * window;
        }
        fft_radix2_in_place(&mut re, &mut im);

        let nyquist = (sample_rate_hz as f32 * 0.5).max(1_000.0);
        let f_min = 55.0f32;
        let f_max = 14_000.0f32.min(nyquist);
        let ratio = (f_max / f_min).powf(1.0 / SPECTRUM_BARS as f32);
        let bin_hz = sample_rate_hz as f32 / FFT_SIZE as f32;

        let mut bars = [0.0f32; SPECTRUM_BARS];
        let mut lo_hz = f_min;
        for bar in &mut bars {
            let hi_hz = lo_hz * ratio;
            let b0 = ((lo_hz / bin_hz).floor() as usize).clamp(1, FFT_SIZE / 2 - 1);
            let b1 = ((hi_hz / bin_hz).ceil() as usize).clamp(b0 + 1, FFT_SIZE / 2);

            let mut energy_sum = 0.0f32;
            let mut peak_mag = 0.0f32;
            for k in b0..b1 {
                let mag = (re[k] * re[k] + im[k] * im[k]).sqrt() / (FFT_SIZE as f32 * 0.25);
                energy_sum += mag;
                if mag > peak_mag {
                    peak_mag = mag;
                }
            }
            let avg_mag = energy_sum / ((b1 - b0).max(1) as f32);
            let blended = peak_mag * 0.65 + avg_mag * 0.35;
            let db = 20.0 * (blended + 1e-6).log10();
            *bar = ((db + 54.0) / 54.0).clamp(0.0, 1.0);
            lo_hz = hi_hz;
        }
        bars
    }

    #[test]
    fn spectrum_fft_plan_matches_baseline_across_sample_rates() {
        for sample_rate in [44_100u32, 48_000u32, 96_000u32] {
            let plan = SpectrumFftPlan::new(sample_rate);
            assert_eq!(plan.sample_rate_hz(), sample_rate);

            // Multi-tone signal spanning low, mid, and high frequency bands + edge samples.
            let mut signal = vec![0.0f32; FFT_SIZE + 128];
            for (i, sample) in signal.iter_mut().enumerate() {
                let t = i as f32 / sample_rate as f32;
                *sample = 0.45 * (2.0 * PI * 90.0 * t).sin()
                    + 0.35 * (2.0 * PI * 620.0 * t).sin()
                    + 0.25 * (2.0 * PI * 2_400.0 * t).sin()
                    + 0.20 * (2.0 * PI * 8_500.0 * t).sin();
            }
            signal[200] = f32::NAN;
            signal[201] = f32::INFINITY;
            signal[202] = 5.0;

            let expected = reference_compute_spectrum_bars_1024(&signal, sample_rate);
            let planned = plan.compute_bars(&signal);
            let compat = compute_spectrum_bars_1024(&signal, sample_rate);

            for (idx, ((&exp, &got), &got_compat)) in expected
                .iter()
                .zip(planned.iter())
                .zip(compat.iter())
                .enumerate()
            {
                let diff = (exp - got).abs();
                assert!(
                    diff <= 1e-6,
                    "sample_rate={sample_rate} band={idx}: expected={exp}, got={got}, diff={diff}"
                );
                assert_eq!(got, got_compat);
            }

            // Short buffer (< FFT_SIZE) and empty buffer parity.
            let short_expected = reference_compute_spectrum_bars_1024(&signal[..256], sample_rate);
            let short_planned = plan.compute_bars(&signal[..256]);
            for (&exp, &got) in short_expected.iter().zip(short_planned.iter()) {
                assert!((exp - got).abs() <= 1e-6);
            }
            assert_eq!(plan.compute_bars(&[]), [0.0; SPECTRUM_BARS]);
        }

        let zero_plan = SpectrumFftPlan::new(0);
        assert_eq!(zero_plan.sample_rate_hz(), 0);
        assert_eq!(
            zero_plan.compute_bars(&[0.5; FFT_SIZE]),
            [0.0; SPECTRUM_BARS]
        );
        assert_eq!(
            compute_spectrum_bars_1024(&[0.5; FFT_SIZE], 0),
            [0.0; SPECTRUM_BARS]
        );
    }

    #[test]
    fn loopback_fft_throttle_caps_high_rate_packets_to_40ms_with_immediate_first_frame() {
        let mut throttle = LoopbackFftThrottle::with_default_interval();
        let t0 = Instant::now();

        // Before reaching FFT_SIZE samples, no FFT is triggered and wait stays short.
        throttle.note_samples_received();
        assert!(!throttle.should_compute(t0, 480));
        assert_eq!(
            throttle.next_wait_duration(t0),
            LOOPBACK_FIRST_FRAME_POLL_INTERVAL
        );

        // First packet reaching FFT_SIZE triggers immediately (zero first-frame latency).
        let t_first = t0 + Duration::from_millis(20);
        throttle.note_samples_received();
        assert!(throttle.should_compute(t_first, FFT_SIZE));
        throttle.mark_computed(t_first);
        assert_eq!(throttle.next_wait_duration(t_first), LOOPBACK_FFT_INTERVAL);

        // Simulate 10ms audio packet arrivals for 200ms after the first frame (20 packets).
        // Only 5 additional FFTs should fire (at +40, +80, +120, +160, +200ms => 25 Hz).
        let mut fft_timestamps = vec![0u64];
        for step in 1..=20u64 {
            let now = t_first + Duration::from_millis(step * 10);
            throttle.note_samples_received();
            if throttle.should_compute(now, FFT_SIZE) {
                throttle.mark_computed(now);
                fft_timestamps.push(step * 10);
            } else {
                let remaining = throttle.next_wait_duration(now);
                assert!(remaining > Duration::ZERO && remaining <= LOOPBACK_FFT_INTERVAL);
            }
        }
        assert_eq!(fft_timestamps, vec![0, 40, 80, 120, 160, 200]);

        // After 40ms with NO new samples, should_compute stays false and next_wait_duration
        // stays non-zero (40ms) to avoid busy-spinning.
        let t_idle = t_first + Duration::from_millis(250);
        assert!(!throttle.should_compute(t_idle, FFT_SIZE));
        assert_eq!(throttle.next_wait_duration(t_idle), LOOPBACK_FFT_INTERVAL);
    }

    #[test]
    fn set_suspended_true_deactivates_loopback_and_wakes_waiter_immediately() {
        let shutdown = Arc::new(AtomicBool::new(false));
        let gsmtc_signal = Arc::new((Mutex::new(GsmtcSignalState::new()), Condvar::new()));
        let loopback_active = Arc::new((Mutex::new(true), Condvar::new()));
        let rebind_epoch = Arc::new(AtomicU64::new(0));

        let started = Arc::new((Mutex::new(false), Condvar::new()));
        let s_wait = Arc::clone(&shutdown);
        let lb_wait = Arc::clone(&loopback_active);
        let ep_wait = Arc::clone(&rebind_epoch);
        let started_bg = Arc::clone(&started);

        let handle = std::thread::spawn(move || {
            {
                let (lock, cvar) = &*started_bg;
                let mut g = lock.lock().unwrap();
                *g = true;
                cvar.notify_one();
            }
            wait_loopback_interruptible(
                &s_wait,
                &lb_wait,
                Some((&ep_wait, 0)),
                Duration::from_secs(5),
            )
        });

        {
            let (lock, cvar) = &*started;
            let mut g = lock.lock().unwrap();
            while !*g {
                g = cvar.wait(g).unwrap();
            }
        }
        // Give the spawned thread a brief moment to enter wait_timeout on loopback_active.
        std::thread::sleep(Duration::from_millis(15));

        let t_suspend = Instant::now();
        apply_runtime_suspended(&gsmtc_signal, &loopback_active, true);

        let woke_as_active = handle.join().unwrap();
        let elapsed = t_suspend.elapsed();
        assert!(!woke_as_active, "waiter should exit inactive on suspend");
        assert!(
            elapsed < Duration::from_millis(500),
            "loopback waiter should wake immediately on suspend, took {elapsed:?}"
        );
        assert!(
            !*loopback_active.0.lock().unwrap(),
            "loopback_active must be false after set_suspended(true)"
        );
        assert!(
            gsmtc_signal.0.lock().unwrap().suspended,
            "gsmtc_signal must be suspended"
        );

        // Resuming GSMTC must not force loopback_active back to true.
        apply_runtime_suspended(&gsmtc_signal, &loopback_active, false);
        assert!(!gsmtc_signal.0.lock().unwrap().suspended);
        assert!(!*loopback_active.0.lock().unwrap());

        // Verify rebind_epoch change and normal short timeout paths in wait_loopback_interruptible.
        assert!(set_loopback_active_flag(&loopback_active, true));
        assert!(!set_loopback_active_flag(&loopback_active, true));
        assert!(wait_loopback_interruptible(
            &shutdown,
            &loopback_active,
            Some((&rebind_epoch, 0)),
            Duration::ZERO,
        ));
        assert!(wait_loopback_interruptible(
            &shutdown,
            &loopback_active,
            Some((&rebind_epoch, 0)),
            Duration::from_millis(10),
        ));
        rebind_epoch.fetch_add(1, Ordering::SeqCst);
        assert!(!wait_loopback_interruptible(
            &shutdown,
            &loopback_active,
            Some((&rebind_epoch, 0)),
            Duration::from_secs(1),
        ));
        assert_eq!(
            LoopbackSessionExit::Deactivated,
            LoopbackSessionExit::Deactivated
        );
        assert_ne!(
            LoopbackSessionExit::Deactivated,
            LoopbackSessionExit::NeedsRebind
        );
    }

    #[test]
    fn decodes_float32_int16_int24_and_int32_pcm_frames_to_mono() {
        // 1 stereo frame: L=+0.5, R=-0.5 -> mono 0.0; frame 2: L=+0.5, R=+0.5 -> mono +0.5
        let mut f32_bytes = Vec::new();
        for s in [0.5f32, -0.5, 0.5, 0.5] {
            f32_bytes.extend_from_slice(&s.to_le_bytes());
        }
        let mut out = Vec::new();
        decode_pcm_frames_to_mono(&mut out, &f32_bytes, 2, 2, PcmSampleEncoding::Float32);
        assert_eq!(out.len(), 2);
        assert!(out[0].abs() < 1e-5);
        assert!((out[1] - 0.5).abs() < 1e-5);

        let mut i16_bytes = Vec::new();
        for s in [16_384i16, 16_384] {
            i16_bytes.extend_from_slice(&s.to_le_bytes());
        }
        out.clear();
        decode_pcm_frames_to_mono(&mut out, &i16_bytes, 1, 2, PcmSampleEncoding::Int16);
        assert!((out[0] - 0.5).abs() < 1e-3);

        // 24-bit signed little-endian: +0.5 = 0x400000, -0.5 = 0xC00000
        let i24_bytes = [
            0x00, 0x00, 0x40, 0x00, 0x00, 0x40, 0x00, 0x00, 0xC0, 0x00, 0x00, 0xC0,
        ];
        out.clear();
        decode_pcm_frames_to_mono(&mut out, &i24_bytes, 2, 2, PcmSampleEncoding::Int24);
        assert!((out[0] - 0.5).abs() < 1e-4);
        assert!((out[1] + 0.5).abs() < 1e-4);

        let half_i32 = (i32::MAX / 2).to_le_bytes();
        let i32_bytes = [
            half_i32[0],
            half_i32[1],
            half_i32[2],
            half_i32[3],
            half_i32[0],
            half_i32[1],
            half_i32[2],
            half_i32[3],
        ];
        out.clear();
        decode_pcm_frames_to_mono(&mut out, &i32_bytes, 1, 2, PcmSampleEncoding::Int32);
        assert!((out[0] - 0.5).abs() < 1e-4);
    }

    #[test]
    fn media_provider_lyric_offsets_delay_and_headphone_select_mutually_exclusive() {
        let mut cfg = AppConfig {
            lyrics_enabled: true,
            lyric_offset_ms: 100,
            lyric_offset_headphone_ms: 250,
            ..Default::default()
        };

        let snap = MediaSnapshot {
            title: "Qing Tian".into(),
            artist: "Jay Chou".into(),
            album: "Ye Hui Mei".into(),
            source_app_id: "Spotify.exe".into(),
            playback: MediaPlaybackState::Playing,
            position_ms: 5_350,
            duration_ms: 269_000,
            captured_unix_ms: 10_000,
            cover: None,
        };
        let key = snap.track_key().unwrap();
        cfg.track_lyric_offsets_ms.insert(key.clone(), 50);

        // Speaker uses global(100) + track(50) = 150ms.
        assert_eq!(effective_lyric_offset_ms(&cfg, false, Some(&key)), 150);
        // Headphone selects headphone(250) + track(50) = 300ms (does NOT add global 100ms).
        assert_eq!(effective_lyric_offset_ms(&cfg, true, Some(&key)), 300);

        let mut provider = MediaProvider::new();
        provider.set_snapshot(Some(snap));
        provider.set_lyrics_bundle(LyricsBundle {
            track_key: key,
            source: LyricSourceKind::Lrclib,
            lines: parse_lrc(
                "[00:05.00]故事的小黄花\n[00:05.20]从出生那年就飘着\n",
                Some("[00:05.00]Little yellow flower\n[00:05.20]Floating since birth\n"),
            ),
        });
        provider.poll_updates(&cfg, true);

        // Positive 300ms delay shifts effective query position: 5350 - 300 = 5050ms -> line at 5000ms (not 5200ms!).
        let (main, sub) = provider.current_lyric_pair(&cfg, 10_000);
        assert_eq!(main.as_deref(), Some("故事的小黄花"));
        assert_eq!(sub.as_deref(), Some("Little yellow flower"));

        let act = provider.to_activity(&cfg, 10_000).unwrap();
        assert_eq!(act.title, "故事的小黄花");
        assert_eq!(act.subtitle.as_deref(), Some("Little yellow flower"));

        // Browser filter suppresses Chrome when enabled.
        cfg.ignore_browser_media = true;
        provider.set_snapshot(Some(MediaSnapshot {
            title: "YouTube Video".into(),
            artist: "Channel".into(),
            album: String::new(),
            source_app_id: "chrome.exe".into(),
            playback: MediaPlaybackState::Playing,
            position_ms: 1_000,
            duration_ms: 60_000,
            captured_unix_ms: 10_000,
            cover: None,
        }));
        assert!(provider.to_activity(&cfg, 10_000).is_none());
    }

    #[test]
    fn parses_lrclib_ncm_and_extracts_accent() {
        let json = r#"{"syncedLyrics":"[00:02.00]Hello\n[00:04.00]World"}"#;
        let lines = parse_lrclib_json(json);
        assert_eq!(lines.len(), 2);
        assert_eq!(lines[0].text, "Hello");

        let ncm_search = r#"{"result":{"songs":[{"id":186016,"name":"晴天"}]}}"#;
        assert_eq!(parse_ncm_search_first_id(ncm_search), Some(186016));

        let ncm_lyr = r#"{
            "lrc": { "lyric": "[00:02.00]Hello\n[00:04.00]World\n" },
            "tlyric": { "lyric": "[00:02.00]你好\n[00:04.00]世界\n" }
        }"#;
        let ncm_lines = parse_ncm_lyric_json(ncm_lyr);
        assert_eq!(ncm_lines.len(), 2);
        assert_eq!(ncm_lines[0].translation.as_deref(), Some("你好"));

        // 4x4 coral-red BGRA image
        let mut bgra = Vec::with_capacity(16 * 4);
        for _ in 0..16 {
            bgra.extend_from_slice(&[60, 80, 230, 255]);
        }
        let thumb = build_cover_thumbnail(4, 4, &bgra, 96).unwrap();
        assert_eq!(thumb.width, 4);
        assert_eq!(thumb.accent_argb, 0xFFE6503C);
    }

    #[test]
    fn translated_amll_skips_netease_lyric_request_and_lrclib() {
        use std::sync::atomic::AtomicUsize;
        use std::time::Duration;

        let calls: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let calls_ref = Arc::clone(&calls);
        let lrclib_get_gate = Arc::new((Mutex::new(false), Condvar::new()));
        let lrclib_get_gate_w = Arc::clone(&lrclib_get_gate);
        let lrclib_search_calls = Arc::new(AtomicUsize::new(0));
        let lrclib_search_calls_w = Arc::clone(&lrclib_search_calls);

        let bundle = fetch_lyrics_with_transport(
            "track-1".into(),
            "Hello",
            "Artist",
            200,
            true,
            true,
            move |url, _timeout| {
                calls_ref.lock().unwrap().push(url.to_string());
                if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":186016,"name":"Hello"}]}}"#.into())
                } else if url.contains("amll-ttml-db.gbclstudio.cn") {
                    Ok(r#"<tt><body><div><p begin="00:05.000"><span>Hello</span><span ttm:role="x-translation">你好</span></p></div></body></tt>"#.into())
                } else if url.contains("lrclib.net/api/get") {
                    let (lock, cvar) = &*lrclib_get_gate_w;
                    let guard = lock.lock().unwrap();
                    let _ = cvar
                        .wait_timeout_while(guard, Duration::from_secs(5), |released| !*released)
                        .unwrap();
                    Err("slow lrclib /api/get".into())
                } else if url.contains("lrclib.net/api/search") {
                    lrclib_search_calls_w.fetch_add(1, Ordering::SeqCst);
                    Err("must be skipped by cancellation".into())
                } else {
                    Err("unexpected or unused endpoint".into())
                }
            },
        );

        // AMLL hit must return immediately while LRCLIB /api/get is still blocked.
        assert!(
            !*lrclib_get_gate.0.lock().unwrap(),
            "AMLL hit must not wait for blocked LRCLIB /api/get"
        );
        {
            let (lock, cvar) = &*lrclib_get_gate;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }

        assert_eq!(bundle.source, LyricSourceKind::AmllTtml);
        assert_eq!(bundle.lines.len(), 1);
        assert_eq!(bundle.lines[0].text, "Hello");
        assert_eq!(bundle.lines[0].translation.as_deref(), Some("你好"));

        let recorded = calls.lock().unwrap();
        assert_eq!(
            recorded
                .iter()
                .filter(|u| u.contains("/api/song/lyric"))
                .count(),
            0,
            "translated AMLL must skip NetEase /api/song/lyric, got calls: {recorded:?}"
        );
        assert_eq!(
            lrclib_search_calls.load(Ordering::SeqCst),
            0,
            "cancelled LRCLIB branch must skip /api/search"
        );

        // Deterministically verify fetch_lrclib_lines exits before /api/search when cancelled mid-flight.
        let cancel_flag = Arc::new(AtomicBool::new(false));
        let cancel_flag_w = Arc::clone(&cancel_flag);
        let search_count = Arc::new(AtomicUsize::new(0));
        let search_count_w = Arc::clone(&search_count);
        let transport = Arc::new(move |url: &str, _timeout: i32| -> Result<String, String> {
            if url.contains("lrclib.net/api/get") {
                cancel_flag_w.store(true, Ordering::Release);
                Err("404".into())
            } else if url.contains("lrclib.net/api/search") {
                search_count_w.fetch_add(1, Ordering::SeqCst);
                Ok(r#"[{"syncedLyrics":"[00:01.00]Should not run"}]"#.into())
            } else {
                Err("unexpected".into())
            }
        });
        let lines = fetch_lrclib_lines("Hello", "Artist", 200, &cancel_flag, &transport);
        assert!(lines.is_empty());
        assert_eq!(search_count.load(Ordering::SeqCst), 0);
    }

    #[test]
    fn lrclib_get_starts_before_netease_search_completes() {
        use std::time::Duration;

        let lrclib_started = Arc::new((Mutex::new(false), Condvar::new()));
        let lrclib_started_w = Arc::clone(&lrclib_started);
        let ncm_saw_lrclib_started = Arc::new(AtomicBool::new(false));
        let ncm_saw_lrclib_started_w = Arc::clone(&ncm_saw_lrclib_started);

        let bundle = fetch_lyrics_with_transport(
            "track-parallel".into(),
            "Parallel",
            "Artist",
            180,
            true,
            true,
            move |url, _timeout| {
                if url.contains("lrclib.net/api/get") {
                    {
                        let (lock, cvar) = &*lrclib_started_w;
                        *lock.lock().unwrap() = true;
                        cvar.notify_all();
                    }
                    Ok(r#"{"syncedLyrics":"[00:03.00]Parallel Line"}"#.into())
                } else if url.contains("/api/search/get/web") {
                    let (lock, cvar) = &*lrclib_started_w;
                    let guard = lock.lock().unwrap();
                    let (guard, _) = cvar
                        .wait_timeout_while(guard, Duration::from_secs(3), |started| !*started)
                        .unwrap();
                    ncm_saw_lrclib_started_w.store(*guard, Ordering::SeqCst);
                    Err("ncm search timed out".into())
                } else {
                    Err("unused".into())
                }
            },
        );

        assert!(
            ncm_saw_lrclib_started.load(Ordering::SeqCst),
            "LRCLIB /api/get must be dispatched before NetEase search completes"
        );
        assert_eq!(bundle.source, LyricSourceKind::Lrclib);
        assert_eq!(bundle.lines.len(), 1);
        assert_eq!(bundle.lines[0].text, "Parallel Line");
    }

    #[test]
    fn amll_retains_priority_when_lrclib_returns_first() {
        use std::time::Duration;

        let lrclib_done = Arc::new((Mutex::new(false), Condvar::new()));
        let lrclib_done_w = Arc::clone(&lrclib_done);

        let bundle = fetch_lyrics_with_transport(
            "track-priority".into(),
            "Priority",
            "Artist",
            210,
            true,
            true,
            move |url, _timeout| {
                if url.contains("lrclib.net/api/get") {
                    let resp = Ok(r#"{"syncedLyrics":"[00:02.00]LRCLIB Line"}"#.into());
                    let (lock, cvar) = &*lrclib_done_w;
                    *lock.lock().unwrap() = true;
                    cvar.notify_all();
                    resp
                } else if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":555,"name":"Priority"}]}}"#.into())
                } else if url.contains("amll-ttml-db.gbclstudio.cn") {
                    // Wait until LRCLIB has already returned before delivering AMLL TTML.
                    let (lock, cvar) = &*lrclib_done_w;
                    let guard = lock.lock().unwrap();
                    let _ = cvar
                        .wait_timeout_while(guard, Duration::from_secs(3), |done| !*done)
                        .unwrap();
                    Ok(r#"<tt><body><div><p begin="00:02.000"><span>AMLL Line</span><span ttm:role="x-translation">AMLL 译文</span></p></div></body></tt>"#.into())
                } else {
                    Err("unused".into())
                }
            },
        );

        assert!(*lrclib_done.0.lock().unwrap());
        assert_eq!(bundle.source, LyricSourceKind::AmllTtml);
        assert_eq!(bundle.lines.len(), 1);
        assert_eq!(bundle.lines[0].text, "AMLL Line");
        assert_eq!(bundle.lines[0].translation.as_deref(), Some("AMLL 译文"));
    }

    #[test]
    fn disabled_amll_and_lrclib_issues_zero_requests() {
        use std::sync::atomic::AtomicUsize;

        let calls = Arc::new(AtomicUsize::new(0));
        let calls_w = Arc::clone(&calls);

        let bundle = fetch_lyrics_with_transport(
            "track-disabled".into(),
            "Song",
            "Artist",
            200,
            false,
            false,
            move |_url, _timeout| {
                calls_w.fetch_add(1, Ordering::SeqCst);
                Err("must not be called".into())
            },
        );

        assert_eq!(bundle.source, LyricSourceKind::None);
        assert!(bundle.lines.is_empty());
        assert_eq!(calls.load(Ordering::SeqCst), 0);
    }

    #[test]
    fn amll_mirror_race_accepts_secondary_without_waiting_for_slow_primary() {
        use std::sync::{Condvar, Mutex};
        use std::time::Duration;

        // Primary mirror blocks on this gate until AFTER `fetch_lyrics_with_transport` returns,
        // proving deterministically that the secondary mirror wins without waiting on primary.
        let primary_gate = Arc::new((Mutex::new(false), Condvar::new()));
        let primary_gate_worker = Arc::clone(&primary_gate);
        let ncm_lyric_calls = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let ncm_lyric_calls_worker = Arc::clone(&ncm_lyric_calls);

        let bundle = fetch_lyrics_with_transport(
            "track-race".into(),
            "Race Song",
            "Artist",
            180,
            true,
            true,
            move |url, _timeout| {
                if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":424242,"name":"Race Song"}]}}"#.into())
                } else if url.contains("amll-ttml-db.gbclstudio.cn") {
                    let (lock, cvar) = &*primary_gate_worker;
                    let guard = lock.lock().unwrap();
                    let _ = cvar
                        .wait_timeout_while(guard, Duration::from_secs(5), |released| !*released)
                        .unwrap();
                    Err("primary mirror timed out".into())
                } else if url.contains("cdn.jsdelivr.net") {
                    Ok(r#"<tt><body><div><p begin="00:02.000"><span>Fast Mirror</span><span ttm:role="x-translation">快速镜像</span></p></div></body></tt>"#.into())
                } else if url.contains("raw.githubusercontent.com") {
                    Err("tertiary mirror unavailable".into())
                } else if url.contains("/api/song/lyric") {
                    ncm_lyric_calls_worker.fetch_add(1, Ordering::SeqCst);
                    Err("should not be called".into())
                } else {
                    Err("unexpected URL".into())
                }
            },
        );

        // Release the primary mirror worker only after we already have the result.
        assert!(
            !*primary_gate.0.lock().unwrap(),
            "primary mirror must still be blocked when secondary wins"
        );
        {
            let (lock, cvar) = &*primary_gate;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }

        assert_eq!(bundle.source, LyricSourceKind::AmllTtml);
        assert_eq!(bundle.lines.len(), 1);
        assert_eq!(bundle.lines[0].text, "Fast Mirror");
        assert_eq!(bundle.lines[0].translation.as_deref(), Some("快速镜像"));
        assert_eq!(ncm_lyric_calls.load(Ordering::SeqCst), 0);
    }

    #[test]
    fn untranslated_amll_fetches_netease_once_and_aligns_translations() {
        let ncm_lyric_calls = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let ncm_lyric_calls_worker = Arc::clone(&ncm_lyric_calls);

        let amll_untranslated = concat!(
            "<tt><body><div>",
            r#"<p begin="00:05.000"><span>Line 0</span></p>"#,
            r#"<p begin="00:10.000"><span>Line 1</span></p>"#,
            r#"<p begin="00:15.000"><span>Line 2</span></p>"#,
            r#"<p begin="00:20.000"><span>Line 3</span></p>"#,
            r#"<p begin="00:25.000"><span>Line 4</span></p>"#,
            "</div></body></tt>"
        );
        let ncm_json = r#"{
            "lrc": { "lyric": "[00:05.00]Line 0\n[00:10.00]Line 1\n[00:15.00]Line 2\n[00:20.00]Line 3\n[00:25.00]Line 4\n" },
            "tlyric": { "lyric": "[00:05.00]译文 0\n[00:10.00]译文 1\n[00:15.00]译文 2\n[00:20.00]译文 3\n[00:25.00]译文 4\n" }
        }"#;

        let bundle = fetch_lyrics_with_transport(
            "track-enrich".into(),
            "Enrich",
            "Artist",
            200,
            true,
            true,
            move |url, _timeout| {
                if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":777,"name":"Enrich"}]}}"#.into())
                } else if url.contains("raw.githubusercontent.com") {
                    Ok(amll_untranslated.to_string())
                } else if url.contains("amll-ttml-db.gbclstudio.cn")
                    || url.contains("cdn.jsdelivr.net")
                {
                    Err("mirror failed".into())
                } else if url.contains("/api/song/lyric") {
                    ncm_lyric_calls_worker.fetch_add(1, Ordering::SeqCst);
                    Ok(ncm_json.to_string())
                } else {
                    Err("unexpected URL".into())
                }
            },
        );

        assert_eq!(bundle.source, LyricSourceKind::AmllTtml);
        assert_eq!(bundle.lines.len(), 5);
        assert_eq!(bundle.lines[0].translation.as_deref(), Some("译文 0"));
        assert_eq!(bundle.lines[4].translation.as_deref(), Some("译文 4"));
        assert_eq!(ncm_lyric_calls.load(Ordering::SeqCst), 1);
    }

    #[test]
    fn amll_miss_preserves_lrclib_and_netease_fallback_priority() {
        let ncm_json = r#"{
            "lrc": { "lyric": "[00:05.00]Line 0\n[00:10.00]Line 1\n[00:15.00]Line 2\n[00:20.00]Line 3\n[00:25.00]Line 4\n" },
            "tlyric": { "lyric": "[00:05.00]译文 0\n[00:10.00]译文 1\n[00:15.00]译文 2\n[00:20.00]译文 3\n[00:25.00]译文 4\n" }
        }"#;
        let lrclib_json = r#"{"syncedLyrics":"[00:05.00]Line 0\n[00:10.00]Line 1\n[00:15.00]Line 2\n[00:20.00]Line 3\n[00:25.00]Line 4"}"#;

        // Case 1: AMLL fails, LRCLIB succeeds + NetEase aligns -> LrclibWithNetEaseTranslation.
        let ncm_calls_1 = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let ncm_calls_1_w = Arc::clone(&ncm_calls_1);
        let bundle_1 = fetch_lyrics_with_transport(
            "track-lrc-tr".into(),
            "Fallback",
            "Artist",
            200,
            true,
            true,
            move |url, _timeout| {
                if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":888,"name":"Fallback"}]}}"#.into())
                } else if url.contains("/api/song/lyric") {
                    ncm_calls_1_w.fetch_add(1, Ordering::SeqCst);
                    Ok(ncm_json.to_string())
                } else if url.contains("lrclib.net/api/get") {
                    Ok(lrclib_json.to_string())
                } else {
                    Err("404".into())
                }
            },
        );
        assert_eq!(
            bundle_1.source,
            LyricSourceKind::LrclibWithNetEaseTranslation
        );
        assert_eq!(bundle_1.lines[0].translation.as_deref(), Some("译文 0"));
        assert_eq!(ncm_calls_1.load(Ordering::SeqCst), 1);

        // Case 2: AMLL fails, LRCLIB fails, NetEase succeeds -> NetEaseLrc (fetched once).
        let ncm_calls_2 = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let ncm_calls_2_w = Arc::clone(&ncm_calls_2);
        let bundle_2 = fetch_lyrics_with_transport(
            "track-ncm-only".into(),
            "Fallback",
            "Artist",
            200,
            true,
            true,
            move |url, _timeout| {
                if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":888,"name":"Fallback"}]}}"#.into())
                } else if url.contains("/api/song/lyric") {
                    ncm_calls_2_w.fetch_add(1, Ordering::SeqCst);
                    Ok(ncm_json.to_string())
                } else {
                    Err("404".into())
                }
            },
        );
        assert_eq!(bundle_2.source, LyricSourceKind::NetEaseLrc);
        assert_eq!(bundle_2.lines.len(), 5);
        assert_eq!(bundle_2.lines[0].translation.as_deref(), Some("译文 0"));
        assert_eq!(ncm_calls_2.load(Ordering::SeqCst), 1);

        // Case 3: Everything fails -> None.
        let bundle_3 = fetch_lyrics_with_transport(
            "track-none".into(),
            "Missing",
            "Artist",
            200,
            true,
            true,
            |_url, _timeout| Err("network error".into()),
        );
        assert_eq!(bundle_3.source, LyricSourceKind::None);
        assert!(bundle_3.lines.is_empty());
    }

    fn make_test_cover(fill: u8, accent_argb: u32) -> Arc<MediaCoverImage> {
        Arc::new(MediaCoverImage {
            width: 96,
            height: 96,
            bgra_premul: vec![fill; 96 * 96 * 4],
            accent_argb,
        })
    }

    fn make_test_snapshot(
        playback: MediaPlaybackState,
        captured_unix_ms: i64,
        cover: Option<Arc<MediaCoverImage>>,
    ) -> MediaSnapshot {
        MediaSnapshot {
            title: "Qing Tian".into(),
            artist: "Jay Chou".into(),
            album: "Ye Hui Mei".into(),
            source_app_id: "Spotify.exe".into(),
            playback,
            position_ms: 42_000,
            duration_ms: 269_000,
            captured_unix_ms,
            cover,
        }
    }

    #[test]
    fn apply_snapshot_ignores_capture_timestamp_when_paused_and_detects_visual_changes() {
        let mut provider = MediaProvider::new();
        let cover = make_test_cover(0x80, 0xFF38BDF8);

        // None -> None is not dirty.
        assert!(!provider.apply_snapshot(None));

        // Initial paused snapshot is dirty.
        let initial =
            make_test_snapshot(MediaPlaybackState::Paused, 1_000, Some(Arc::clone(&cover)));
        assert!(provider.apply_snapshot(Some(initial)));
        assert_eq!(provider.latest().unwrap().captured_unix_ms, 1_000);

        // Simulated 10s paused polling (9 polls at 1100 ms intervals): only captured_unix_ms advances.
        let mut redundant_redraws = 0usize;
        for poll_idx in 1..=9 {
            let polled = make_test_snapshot(
                MediaPlaybackState::Paused,
                1_000 + poll_idx * 1_100,
                Some(Arc::clone(&cover)),
            );
            if provider.apply_snapshot(Some(polled)) {
                redundant_redraws += 1;
            }
        }
        assert_eq!(redundant_redraws, 0);
        // Original snapshot (and its captured_unix_ms) remained untouched.
        assert_eq!(provider.latest().unwrap().captured_unix_ms, 1_000);

        // Title change triggers dirty.
        let mut title_changed =
            make_test_snapshot(MediaPlaybackState::Paused, 12_000, Some(Arc::clone(&cover)));
        title_changed.title = "Dao Xiang".into();
        assert!(provider.apply_snapshot(Some(title_changed.clone())));

        // Playback state change triggers dirty.
        let mut playback_changed = title_changed.clone();
        playback_changed.playback = MediaPlaybackState::Playing;
        playback_changed.captured_unix_ms = 13_000;
        assert!(provider.apply_snapshot(Some(playback_changed.clone())));

        // While playing with unchanged position_ms, captured_unix_ms anchor is preserved
        // so interpolated_position_ms continues advancing smoothly.
        let mut playing_poll = playback_changed.clone();
        playing_poll.captured_unix_ms = 13_450;
        assert!(!provider.apply_snapshot(Some(playing_poll)));
        assert_eq!(provider.latest().unwrap().captured_unix_ms, 13_000);
        assert_eq!(
            provider.latest().unwrap().interpolated_position_ms(13_900),
            42_900
        );

        // Position change triggers dirty.
        let mut pos_changed = playback_changed.clone();
        pos_changed.position_ms = 45_000;
        pos_changed.captured_unix_ms = 14_000;
        assert!(provider.apply_snapshot(Some(pos_changed.clone())));

        // Cover removal and late-arriving cover retry both trigger dirty.
        let mut no_cover = pos_changed.clone();
        no_cover.cover = None;
        no_cover.captured_unix_ms = 15_000;
        assert!(provider.apply_snapshot(Some(no_cover.clone())));

        let mut cover_arrived = no_cover.clone();
        cover_arrived.cover = Some(make_test_cover(0xCC, 0xFFE6503C));
        cover_arrived.captured_unix_ms = 16_000;
        assert!(provider.apply_snapshot(Some(cover_arrived)));

        // Clearing active session triggers dirty, subsequent None does not.
        assert!(provider.apply_snapshot(None));
        assert!(!provider.apply_snapshot(None));
    }

    #[test]
    fn snapshot_cover_arc_shares_allocation_and_visual_eq_handles_value_fallback() {
        let cached_cover = Some(make_test_cover(0x55, 0xFF38BDF8));
        let snap1 = make_test_snapshot(MediaPlaybackState::Paused, 1_000, cached_cover.clone());
        let snap2 = make_test_snapshot(MediaPlaybackState::Paused, 2_100, cached_cover.clone());

        let c1 = snap1.cover.as_ref().unwrap();
        let c2 = snap2.cover.as_ref().unwrap();
        assert!(Arc::ptr_eq(c1, c2));
        assert_eq!(Arc::strong_count(c1), 3);
        assert!(snap1.visual_eq(&snap2));
        assert_ne!(snap1, snap2); // Full PartialEq still distinguishes captured_unix_ms.

        // Distinct Arc with identical pixel contents still compares visually equal via fallback.
        let snap_same_val = make_test_snapshot(
            MediaPlaybackState::Paused,
            3_200,
            Some(make_test_cover(0x55, 0xFF38BDF8)),
        );
        assert!(!Arc::ptr_eq(c1, snap_same_val.cover.as_ref().unwrap()));
        assert!(snap1.visual_eq(&snap_same_val));

        // Distinct Arc with different pixel contents is not visually equal.
        let snap_diff_val = make_test_snapshot(
            MediaPlaybackState::Paused,
            4_300,
            Some(make_test_cover(0x99, 0xFF38BDF8)),
        );
        assert!(!snap1.visual_eq(&snap_diff_val));
    }

    #[test]
    fn spectrum_analyzer_smooths_clamps_sanitizes_and_decays_toward_zero() {
        let mut analyzer = SpectrumAnalyzer::default();
        assert_eq!(analyzer.bars(), [0.0; SPECTRUM_BARS]);
        assert!(!analyzer.decay_toward_zero());

        // Attack (0.62), clamping (>1.0 and <0.0), non-finite sanitization, and floor snapping (<0.004).
        analyzer.update_target([
            1.0,
            2.5,
            -0.5,
            f32::NAN,
            f32::INFINITY,
            f32::NEG_INFINITY,
            0.005, // 0.005 * 0.62 = 0.0031 < 0.004 -> snaps to 0.0
            0.01,  // 0.01 * 0.62 = 0.0062 >= 0.004 -> retained
        ]);
        let bars = analyzer.bars();
        assert!((bars[0] - 0.62).abs() < 1e-6);
        assert!((bars[1] - 0.62).abs() < 1e-6);
        assert_eq!(bars[2], 0.0);
        assert_eq!(bars[3], 0.0);
        assert_eq!(bars[4], 0.0);
        assert_eq!(bars[5], 0.0);
        assert_eq!(bars[6], 0.0);
        assert!((bars[7] - 0.0062).abs() < 1e-6);

        // Release smoothing (0.22) toward 0.0 and non-finite targets, plus floor snapping.
        analyzer.update_target([
            0.0,
            f32::NAN,
            0.0,
            0.0,
            0.0,
            0.0,
            0.0,
            0.0, // 0.0062 * (1 - 0.22) = 0.004836 >= 0.004
        ]);
        let released = analyzer.bars();
        let expected_release = 0.62 * (1.0 - 0.22);
        assert!((released[0] - expected_release).abs() < 1e-6);
        assert!((released[1] - expected_release).abs() < 1e-6);
        assert!((released[7] - 0.0062 * 0.78).abs() < 1e-6);

        // One more release pushes bar[7] below 0.004 -> snaps to 0.0.
        analyzer.update_target([0.0; SPECTRUM_BARS]);
        assert_eq!(analyzer.bars()[7], 0.0);

        // Decay scales active bars by 0.72 and snaps bars < 0.008 to 0.0.
        let mut decayer = SpectrumAnalyzer::new();
        decayer.update_target([0.5, 0.015, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0]);
        let before_decay = decayer.bars();
        // bar[0] = 0.31 -> * 0.72 = 0.2232 (>= 0.008); bar[1] = 0.0093 -> * 0.72 = 0.006696 (< 0.008 -> 0.0)
        assert!(decayer.decay_toward_zero());
        let after_one = decayer.bars();
        assert!((after_one[0] - before_decay[0] * 0.72).abs() < 1e-6);
        assert_eq!(after_one[1], 0.0);

        // Repeated decay settles to all zeros and returns false.
        let mut steps = 0;
        while decayer.decay_toward_zero() {
            steps += 1;
            assert!(steps < 64, "decay should settle within bounded steps");
        }
        assert_eq!(decayer.bars(), [0.0; SPECTRUM_BARS]);
    }

    #[test]
    fn parse_lrclib_json_handles_array_fallback_empty_items_and_invalid_json() {
        assert!(parse_lrclib_json("not valid json").is_empty());
        assert!(parse_lrclib_json(r#"{"syncedLyrics":""}"#).is_empty());
        assert!(parse_lrclib_json(r#"{"syncedLyrics":"unsynced plain text"}"#).is_empty());

        let array_json = r#"[
            {"id": 1},
            {"id": 2, "syncedLyrics": ""},
            {"id": 3, "syncedLyrics": "plain text without timestamps"},
            {"id": 4, "syncedLyrics": "[00:03.00]First valid\n[00:06.50]Second line"},
            {"id": 5, "syncedLyrics": "[00:01.00]Later item ignored"}
        ]"#;
        let lines = parse_lrclib_json(array_json);
        assert_eq!(lines.len(), 2);
        assert_eq!(lines[0].time_ms, 3_000);
        assert_eq!(lines[0].text, "First valid");
        assert_eq!(lines[1].time_ms, 6_500);
        assert_eq!(lines[1].text, "Second line");

        let all_empty_array = r#"[{"id": 1, "syncedLyrics": ""}, {"id": 2}]"#;
        assert!(parse_lrclib_json(all_empty_array).is_empty());
    }

    #[test]
    fn parse_ncm_lyric_json_handles_yrc_precedence_fallbacks_and_invalid_json() {
        assert!(parse_ncm_lyric_json("{invalid").is_empty());
        assert!(parse_ncm_lyric_json("{}").is_empty());

        // YRC with both ytlrc and tlyric -> ytlrc takes precedence.
        let yrc_with_ytlrc = r#"{
            "yrc": { "lyric": "[1000,1000](1000,500,0)Hel(1500,500,0)lo\n" },
            "ytlrc": { "lyric": "[00:01.00]来自ytlrc\n" },
            "tlyric": { "lyric": "[00:01.00]来自tlyric\n" },
            "lrc": { "lyric": "[00:01.00]Fallback LRC\n" }
        }"#;
        let lines = parse_ncm_lyric_json(yrc_with_ytlrc);
        assert_eq!(lines[0].text, "Hello");
        assert_eq!(lines[0].translation.as_deref(), Some("来自ytlrc"));

        // YRC with blank ytlrc falls back to tlyric.
        let yrc_with_tlyric_fallback = r#"{
            "yrc": { "lyric": "[2000,1000](2000,1000,0)World\n" },
            "ytlrc": { "lyric": "   \n  " },
            "tlyric": { "lyric": "[00:02.00]世界\n" }
        }"#;
        let lines = parse_ncm_lyric_json(yrc_with_tlyric_fallback);
        assert_eq!(lines[0].text, "World");
        assert_eq!(lines[0].translation.as_deref(), Some("世界"));

        // Unparseable / empty-result YRC falls through to LRC + tlyric.
        let empty_yrc_fallthrough = r#"{
            "yrc": { "lyric": "{\"t\":0,\"c\":[{\"tx\":\"metadata only\"}]}\n" },
            "lrc": { "lyric": "[00:03.00]LRC Line\n" },
            "tlyric": { "lyric": "[00:03.00]LRC 译文\n" }
        }"#;
        let lines = parse_ncm_lyric_json(empty_yrc_fallthrough);
        assert_eq!(lines.len(), 1);
        assert_eq!(lines[0].text, "LRC Line");
        assert_eq!(lines[0].translation.as_deref(), Some("LRC 译文"));
    }

    #[test]
    fn media_provider_is_playing_visible_respects_config_source_and_state() {
        let mut provider = MediaProvider::default();
        assert_eq!(provider.spectrum_bars(), [0.0; SPECTRUM_BARS]);

        let mut cfg = AppConfig {
            media_enabled: true,
            ignore_browser_media: true,
            ..Default::default()
        };

        // Missing snapshot -> false.
        assert!(!provider.is_playing_visible(&cfg));

        // Playing non-browser snapshot -> true.
        let playing = make_test_snapshot(MediaPlaybackState::Playing, 1_000, None);
        provider.set_snapshot(Some(playing.clone()));
        assert!(provider.is_playing_visible(&cfg));

        // Disabled media config -> false.
        cfg.media_enabled = false;
        assert!(!provider.is_playing_visible(&cfg));
        cfg.media_enabled = true;

        // Paused and Stopped -> false.
        let mut paused = playing.clone();
        paused.playback = MediaPlaybackState::Paused;
        provider.set_snapshot(Some(paused));
        assert!(!provider.is_playing_visible(&cfg));

        let mut stopped = playing.clone();
        stopped.playback = MediaPlaybackState::Stopped;
        provider.set_snapshot(Some(stopped));
        assert!(!provider.is_playing_visible(&cfg));

        // Browser source suppressed only when ignore_browser_media is enabled.
        let mut browser = playing;
        browser.source_app_id = "msedge.exe".into();
        provider.set_snapshot(Some(browser));
        assert!(!provider.is_playing_visible(&cfg));

        cfg.ignore_browser_media = false;
        assert!(provider.is_playing_visible(&cfg));
    }

    #[test]
    fn poll_updates_handles_empty_eviction_and_disconnected_lyric_channel() {
        let cfg = AppConfig {
            media_enabled: true,
            lyrics_enabled: false,
            ..Default::default()
        };
        let mut provider = MediaProvider::new();
        let snap = make_test_snapshot(MediaPlaybackState::Playing, 1_000, None);
        let current_key = snap.track_key().unwrap();
        provider.set_snapshot(Some(snap));

        // Empty channel poll leaves persistent worker intact and returns false.
        let (tx, rx) = mpsc::channel();
        provider.lyrics_worker = Some(LyricsWorker {
            pending: Arc::new((Mutex::new(None), Condvar::new())),
            shutdown: Arc::new(AtomicBool::new(false)),
            result_rx: rx,
            thread: None,
        });
        provider.in_flight_lyric_key = Some(current_key.clone());
        assert!(!provider.poll_updates(&cfg, false));
        assert!(provider.lyrics_worker.is_some());
        assert_eq!(
            provider.in_flight_lyric_key.as_deref(),
            Some(current_key.as_str())
        );

        // Seed 64 entries in lyrics_cache to trigger cache eviction on receive.
        for i in 0..64 {
            provider.set_lyrics_bundle(LyricsBundle {
                track_key: format!("seed-{i}"),
                source: LyricSourceKind::Lrclib,
                lines: Vec::new(),
            });
        }
        assert_eq!(provider.lyrics_cache.len(), 64);

        // Stale track result is cached (triggering eviction) without clearing current in-flight key or marking dirty.
        tx.send(LyricsBundle {
            track_key: "stale-track".into(),
            source: LyricSourceKind::Lrclib,
            lines: parse_lrc("[00:01.00]Stale\n", None),
        })
        .unwrap();
        assert!(!provider.poll_updates(&cfg, false));
        assert_eq!(provider.lyrics_cache.len(), 1);
        assert!(provider.lyrics_cache.contains_key("stale-track"));
        assert!(!provider.lyrics_cache.contains_key("seed-0"));
        assert_eq!(
            provider.in_flight_lyric_key.as_deref(),
            Some(current_key.as_str())
        );

        // Current track result marks dirty and clears in-flight key while keeping persistent worker alive.
        tx.send(LyricsBundle {
            track_key: current_key.clone(),
            source: LyricSourceKind::AmllTtml,
            lines: parse_lrc("[00:01.00]Fresh\n", None),
        })
        .unwrap();
        assert!(provider.poll_updates(&cfg, false));
        assert!(provider.lyrics_cache.contains_key(&current_key));
        assert!(provider.lyrics_worker.is_some());
        assert!(provider.in_flight_lyric_key.is_none());

        // Disconnected channel clears worker and in-flight state and returns false.
        let (tx_drop, rx_drop) = mpsc::channel::<LyricsBundle>();
        drop(tx_drop);
        provider.lyrics_worker = Some(LyricsWorker {
            pending: Arc::new((Mutex::new(None), Condvar::new())),
            shutdown: Arc::new(AtomicBool::new(false)),
            result_rx: rx_drop,
            thread: None,
        });
        provider.in_flight_lyric_key = Some("dropped-key".into());
        assert!(!provider.poll_updates(&cfg, false));
        assert!(provider.lyrics_worker.is_none());
        assert!(provider.in_flight_lyric_key.is_none());
    }

    #[test]
    fn persistent_lyrics_worker_coalesces_rapid_track_changes_on_single_thread() {
        use std::thread::ThreadId;
        use std::time::{Duration, Instant};

        let make_track = |title: &str| MediaSnapshot {
            title: title.into(),
            artist: "Artist".into(),
            album: "Album".into(),
            source_app_id: "Spotify.exe".into(),
            playback: MediaPlaybackState::Playing,
            position_ms: 1_000,
            duration_ms: 180_000,
            captured_unix_ms: 10_000,
            cover: None,
        };

        let track_a = make_track("Track A");
        let track_b = make_track("Track B");
        let track_c = make_track("Track C");
        let key_a = track_a.track_key().unwrap();
        let key_b = track_b.track_key().unwrap();
        let key_c = track_c.track_key().unwrap();

        let entered_a = Arc::new((Mutex::new(false), Condvar::new()));
        let release_a = Arc::new((Mutex::new(false), Condvar::new()));
        let executed: Arc<Mutex<Vec<(String, ThreadId)>>> = Arc::new(Mutex::new(Vec::new()));

        let entered_a_w = Arc::clone(&entered_a);
        let release_a_w = Arc::clone(&release_a);
        let executed_w = Arc::clone(&executed);
        let key_a_w = key_a.clone();

        let mut provider = MediaProvider::new();
        provider.test_lyrics_fetcher = Some(Arc::new(move |req: LyricsRequest| {
            executed_w
                .lock()
                .unwrap()
                .push((req.track_key.clone(), std::thread::current().id()));
            if req.track_key == key_a_w {
                {
                    let (lock, cvar) = &*entered_a_w;
                    *lock.lock().unwrap() = true;
                    cvar.notify_all();
                }
                let (lock, cvar) = &*release_a_w;
                let guard = lock.lock().unwrap();
                let _ = cvar
                    .wait_timeout_while(guard, Duration::from_secs(5), |go| !*go)
                    .unwrap();
            }
            LyricsBundle {
                track_key: req.track_key,
                source: LyricSourceKind::Lrclib,
                lines: parse_lrc(&format!("[00:01.00]{}\n", req.title), None),
            }
        }));

        // With lyrics_enabled == false, worker must stay unspawned (lazy startup).
        let mut cfg = AppConfig {
            media_enabled: true,
            lyrics_enabled: false,
            ..Default::default()
        };
        provider.set_snapshot(Some(track_a));
        assert!(!provider.poll_updates(&cfg, false));
        assert!(provider.lyrics_worker.is_none());
        assert!(executed.lock().unwrap().is_empty());

        // Enable lyrics -> lazily spawns one persistent worker and starts Track A.
        cfg.lyrics_enabled = true;
        provider.poll_updates(&cfg, false);
        assert!(provider.lyrics_worker.is_some());

        // Wait until worker is actively executing Track A.
        {
            let (lock, cvar) = &*entered_a;
            let guard = lock.lock().unwrap();
            let (guard, _) = cvar
                .wait_timeout_while(guard, Duration::from_secs(3), |entered| !*entered)
                .unwrap();
            assert!(*guard, "worker should enter Track A fetch");
        }

        // Rapidly switch A -> B -> C while A is still in flight; B must be overwritten by C.
        provider.set_snapshot(Some(track_b));
        provider.poll_updates(&cfg, false);
        provider.set_snapshot(Some(track_c));
        provider.poll_updates(&cfg, false);

        // Release Track A so the worker finishes A and immediately picks up C (skipping B).
        {
            let (lock, cvar) = &*release_a;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }

        let deadline = Instant::now() + Duration::from_secs(3);
        let mut saw_dirty = false;
        while Instant::now() < deadline {
            if provider.poll_updates(&cfg, false) {
                saw_dirty = true;
            }
            if provider.lyrics_cache.contains_key(&key_c) {
                break;
            }
            std::thread::sleep(Duration::from_millis(5));
        }

        assert!(saw_dirty, "receiving current Track C must mark dirty");
        assert!(provider.lyrics_cache.contains_key(&key_a));
        assert!(!provider.lyrics_cache.contains_key(&key_b));
        assert!(provider.lyrics_cache.contains_key(&key_c));
        assert!(provider.in_flight_lyric_key.is_none());

        let log = executed.lock().unwrap();
        let keys: Vec<&str> = log.iter().map(|(k, _)| k.as_str()).collect();
        assert_eq!(
            keys,
            vec![key_a.as_str(), key_c.as_str()],
            "intermediate Track B must be coalesced and skipped"
        );
        assert_eq!(
            log[0].1, log[1].1,
            "all lyric fetches must reuse the same persistent worker thread"
        );

        provider.stop();
        assert!(provider.lyrics_worker.is_none());
    }

    #[test]
    fn to_activity_covers_disabled_stopped_blank_paused_and_playing_fallback() {
        let mut cfg = AppConfig {
            media_enabled: false,
            lyrics_enabled: true,
            ..Default::default()
        };
        let mut provider = MediaProvider::new();

        // Missing snapshot -> None.
        assert!(provider.to_activity(&cfg, 10_000).is_none());

        // Disabled config with valid playing snapshot -> None.
        let snap = make_test_snapshot(
            MediaPlaybackState::Playing,
            10_000,
            Some(make_test_cover(0x40, 0xFF123456)),
        );
        let key = snap.track_key().unwrap();
        provider.set_snapshot(Some(snap.clone()));
        provider.set_lyrics_bundle(LyricsBundle {
            track_key: key,
            source: LyricSourceKind::Lrclib,
            lines: parse_lrc("[00:40.00]Lyric Line\n", Some("[00:40.00]歌词翻译\n")),
        });
        assert!(provider.to_activity(&cfg, 10_000).is_none());

        cfg.media_enabled = true;

        // Stopped snapshot -> None.
        let mut stopped = snap.clone();
        stopped.playback = MediaPlaybackState::Stopped;
        provider.set_snapshot(Some(stopped));
        assert!(provider.to_activity(&cfg, 10_000).is_none());

        // Blank title -> None.
        let mut blank_title = snap.clone();
        blank_title.title = "   ".into();
        provider.set_snapshot(Some(blank_title));
        assert!(provider.to_activity(&cfg, 10_000).is_none());

        // Paused snapshot: Low priority, pause glyph, MEDIA_PAUSED weight, ignores cached lyrics.
        let mut paused = snap.clone();
        paused.playback = MediaPlaybackState::Paused;
        provider.set_snapshot(Some(paused));
        let paused_act = provider.to_activity(&cfg, 10_000).unwrap();
        assert_eq!(paused_act.title, "Qing Tian");
        assert_eq!(paused_act.subtitle.as_deref(), Some("Jay Chou"));
        assert_eq!(paused_act.priority, ActivityPriority::Low);
        assert_eq!(paused_act.glyph, "\u{E769}");
        assert_eq!(
            paused_act.main_slot_weight,
            Some(dland_core::activity::IslandSlotWeights::MEDIA_PAUSED)
        );
        assert_eq!(
            paused_act.accent_color,
            Some(dland_core::annotation::Rgba::rgb(0x12, 0x34, 0x56))
        );
        match paused_act.payload {
            dland_core::activity::ActivityPayload::Media {
                is_playing,
                lyric,
                lyric_sub,
                track_duration_ms,
                album_title,
                playback_rate,
                ..
            } => {
                assert!(!is_playing);
                assert!(lyric.is_none());
                assert!(lyric_sub.is_none());
                assert_eq!(track_duration_ms, Some(269_000));
                assert_eq!(album_title.as_deref(), Some("Ye Hui Mei"));
                assert_eq!(playback_rate, 0.0);
            }
            other => panic!("expected Media payload, got {other:?}"),
        }

        // Playing fallback without lyrics, empty artist/album, zero duration, and default accent.
        cfg.lyrics_enabled = false;
        let playing_fallback = MediaSnapshot {
            title: "Instrumental Track".into(),
            artist: String::new(),
            album: String::new(),
            source_app_id: "Spotify.exe".into(),
            playback: MediaPlaybackState::Playing,
            position_ms: 5_000,
            duration_ms: 0,
            captured_unix_ms: 10_000,
            cover: None,
        };
        provider.set_snapshot(Some(playing_fallback));
        let play_act = provider.to_activity(&cfg, 12_000).unwrap();
        assert_eq!(play_act.title, "Instrumental Track");
        assert!(play_act.subtitle.is_none());
        assert_eq!(play_act.priority, ActivityPriority::Normal);
        assert_eq!(play_act.glyph, "\u{E8D6}");
        assert_eq!(
            play_act.main_slot_weight,
            Some(dland_core::activity::IslandSlotWeights::MEDIA_PLAYING)
        );
        assert_eq!(
            play_act.accent_color,
            Some(dland_core::annotation::Rgba::rgb(0x38, 0xBD, 0xF8))
        );
        assert!(play_act.progress.is_none());
        match play_act.payload {
            dland_core::activity::ActivityPayload::Media {
                is_playing,
                lyric,
                lyric_sub,
                track_position_ms,
                track_duration_ms,
                album_title,
                playback_rate,
                ..
            } => {
                assert!(is_playing);
                assert!(lyric.is_none());
                assert!(lyric_sub.is_none());
                assert_eq!(track_position_ms, Some(7_000));
                assert!(track_duration_ms.is_none());
                assert!(album_title.is_none());
                assert_eq!(playback_rate, 1.0);
            }
            other => panic!("expected Media payload, got {other:?}"),
        }
    }

    #[test]
    fn fetch_lyrics_with_transport_handles_blank_title_empty_artist_search_fallback_and_mad_rejection()
     {
        use std::sync::Mutex;

        // 1. Blank / whitespace-only title returns immediately without any HTTP calls.
        let calls_blank = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let calls_blank_w = Arc::clone(&calls_blank);
        let blank_bundle = fetch_lyrics_with_transport(
            "track-blank".into(),
            "   \t\n ",
            "Artist",
            180,
            true,
            true,
            move |_url, _timeout| {
                calls_blank_w.fetch_add(1, Ordering::SeqCst);
                Err("should not be called".into())
            },
        );
        assert_eq!(blank_bundle.track_key, "track-blank");
        assert_eq!(blank_bundle.source, LyricSourceKind::None);
        assert!(blank_bundle.lines.is_empty());
        assert_eq!(calls_blank.load(Ordering::SeqCst), 0);

        // 2. Empty artist query + LRCLIB /api/get empty -> falls back to /api/search,
        //    and NetEase translation rejected by MAD gate downgrades source to LyricSourceKind::Lrclib.
        let calls: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let calls_ref = Arc::clone(&calls);

        let lrclib_search_json = serde_json::json!([
            {
                "syncedLyrics": concat!(
                    "[00:10.00]Line 0\n",
                    "[00:20.00]Line 1\n",
                    "[00:30.00]Line 2\n",
                    "[00:40.00]Line 3\n",
                    "[00:50.00]Line 4\n"
                )
            }
        ])
        .to_string();

        // Deltas vs LRCLIB are [-2000ms, -1500ms, 0ms, +1500ms, +2000ms]:
        // median delta = 0ms (passes median gate), MAD = 1500ms (> ALIGNMENT_MAX_MAD_MS -> RejectedByGate).
        let ncm_misaligned_json = serde_json::json!({
            "lrc": {
                "lyric": concat!(
                    "[00:12.00]Line 0\n",
                    "[00:21.50]Line 1\n",
                    "[00:30.00]Line 2\n",
                    "[00:38.50]Line 3\n",
                    "[00:48.00]Line 4\n"
                )
            },
            "tlyric": {
                "lyric": concat!(
                    "[00:12.00]译文 0\n",
                    "[00:21.50]译文 1\n",
                    "[00:30.00]译文 2\n",
                    "[00:38.50]译文 3\n",
                    "[00:48.00]译文 4\n"
                )
            }
        })
        .to_string();

        let bundle = fetch_lyrics_with_transport(
            "track-mad-reject".into(),
            "SoloSong",
            "   ",
            8, // <= 10s so &duration= is omitted
            false,
            true,
            move |url, _timeout| {
                calls_ref.lock().unwrap().push(url.to_string());
                if url.contains("/api/search/get/web") {
                    Ok(r#"{"result":{"songs":[{"id":999,"name":"SoloSong"}]}}"#.into())
                } else if url.contains("lrclib.net/api/get?") {
                    Ok(r#"{"syncedLyrics":""}"#.into())
                } else if url.contains("lrclib.net/api/search?") {
                    Ok(lrclib_search_json.clone())
                } else if url.contains("/api/song/lyric") {
                    Ok(ncm_misaligned_json.clone())
                } else {
                    Err("unexpected url".into())
                }
            },
        );

        assert_eq!(bundle.source, LyricSourceKind::Lrclib);
        assert_eq!(bundle.lines.len(), 5);
        assert!(bundle.lines.iter().all(|l| l.translation.is_none()));

        let recorded = calls.lock().unwrap();
        assert!(
            recorded
                .iter()
                .any(|u| u.contains("/api/search/get/web?s=SoloSong&type=1")),
            "empty artist should query title only, got {recorded:?}"
        );
        assert!(
            recorded.iter().any(|u| u
                .contains("lrclib.net/api/get?track_name=SoloSong&artist_name=")
                && !u.contains("&duration=")),
            "expected /api/get without duration param, got {recorded:?}"
        );
        assert!(
            recorded
                .iter()
                .any(|u| u.contains("lrclib.net/api/search?q=SoloSong%20")),
            "expected fallback to /api/search, got {recorded:?}"
        );

        // 3. LRCLIB /api/get error also falls back to /api/search, and when NCM lyric is empty returns Lrclib.
        let err_fallback = fetch_lyrics_with_transport(
            "track-err-fallback".into(),
            "Fallback",
            "Singer",
            120,
            false,
            true,
            move |url, _timeout| {
                if url.contains("/api/search/get/web") {
                    Err("ncm search failed".into())
                } else if url.contains("lrclib.net/api/get?") {
                    Err("404 not found".into())
                } else if url.contains("lrclib.net/api/search?") {
                    Ok(r#"[{"syncedLyrics":"[00:01.00]Found via search\n"}]"#.into())
                } else {
                    Err("unexpected url".into())
                }
            },
        );
        assert_eq!(err_fallback.source, LyricSourceKind::Lrclib);
        assert_eq!(err_fallback.lines.len(), 1);
        assert_eq!(err_fallback.lines[0].text, "Found via search");
    }

    #[test]
    fn compute_spectrum_bars_1024_guards_empty_zero_rate_and_non_finite_samples() {
        assert_eq!(
            compute_spectrum_bars_1024(&[], 48_000),
            [0.0; SPECTRUM_BARS]
        );
        assert_eq!(
            compute_spectrum_bars_1024(&[0.5; FFT_SIZE], 0),
            [0.0; SPECTRUM_BARS]
        );

        // All non-finite samples (NaN, +Inf, -Inf) are sanitized to 0.0.
        let mut non_finite = vec![0.0f32; FFT_SIZE];
        for (i, sample) in non_finite.iter_mut().enumerate() {
            *sample = match i % 3 {
                0 => f32::NAN,
                1 => f32::INFINITY,
                _ => f32::NEG_INFINITY,
            };
        }
        let cleaned = compute_spectrum_bars_1024(&non_finite, 48_000);
        assert!(cleaned.iter().all(|&b| b.is_finite() && b == 0.0));

        // Mixed finite + non-finite samples produce finite bars in 0.0..=1.0.
        let mut mixed = vec![0.0f32; FFT_SIZE];
        for (i, sample) in mixed.iter_mut().enumerate() {
            *sample = if i % 16 == 0 {
                f32::NAN
            } else if i % 16 == 8 {
                f32::INFINITY
            } else {
                (2.0 * PI * 1_000.0 * (i as f32 / 48_000.0)).sin()
            };
        }
        let mixed_bars = compute_spectrum_bars_1024(&mixed, 48_000);
        assert!(
            mixed_bars
                .iter()
                .all(|&b| b.is_finite() && (0.0..=1.0).contains(&b))
        );
    }

    #[test]
    fn build_cover_thumbnail_and_decode_pcm_frames_guard_zero_and_truncated_inputs() {
        // build_cover_thumbnail zero dimensions and truncated buffers -> None.
        let pixel = [10u8, 20, 30, 255];
        assert!(build_cover_thumbnail(0, 1, &pixel, 96).is_none());
        assert!(build_cover_thumbnail(1, 0, &pixel, 96).is_none());
        assert!(build_cover_thumbnail(1, 1, &pixel, 0).is_none());
        assert!(build_cover_thumbnail(2, 2, &pixel, 96).is_none());
        assert!(build_cover_thumbnail(u32::MAX, u32::MAX, &pixel, 96).is_none());

        // Downsampling + alpha premultiplication check: 4x2 half-transparent image -> max_dim=2 -> 2x1.
        let mut half_alpha = Vec::with_capacity(8 * 4);
        for _ in 0..8 {
            half_alpha.extend_from_slice(&[200, 100, 50, 128]);
        }
        let thumb = build_cover_thumbnail(4, 2, &half_alpha, 2).unwrap();
        assert_eq!(thumb.width, 2);
        assert_eq!(thumb.height, 1);
        assert_eq!(thumb.bgra_premul.len(), 8);
        assert_eq!(thumb.bgra_premul[3], 128);
        assert!(thumb.bgra_premul[0] <= 128);

        // decode_pcm_frames_to_mono zero frames / zero channels / truncated buffer / non-finite Float32.
        let mut out = Vec::new();
        decode_pcm_frames_to_mono(&mut out, &[0u8; 16], 0, 2, PcmSampleEncoding::Float32);
        assert!(out.is_empty());

        decode_pcm_frames_to_mono(&mut out, &[0u8; 16], 2, 0, PcmSampleEncoding::Int16);
        assert!(out.is_empty());

        // Truncated Int16 stereo buffer: 6 bytes can hold only 1 complete 4-byte frame despite frames=4.
        let mut trunc_i16 = Vec::new();
        trunc_i16.extend_from_slice(&16_384i16.to_le_bytes());
        trunc_i16.extend_from_slice(&16_384i16.to_le_bytes());
        trunc_i16.extend_from_slice(&[0x00, 0x40]); // partial 2nd frame
        decode_pcm_frames_to_mono(&mut out, &trunc_i16, 4, 2, PcmSampleEncoding::Int16);
        assert_eq!(out.len(), 1);
        assert!((out[0] - 0.5).abs() < 1e-3);

        // Float32 with NaN and +Inf in stereo frame: non-finite channel is ignored, finite channel averaged.
        let mut f32_non_finite = Vec::new();
        f32_non_finite.extend_from_slice(&f32::NAN.to_le_bytes());
        f32_non_finite.extend_from_slice(&1.0f32.to_le_bytes());
        f32_non_finite.extend_from_slice(&f32::INFINITY.to_le_bytes());
        f32_non_finite.extend_from_slice(&f32::NEG_INFINITY.to_le_bytes());
        out.clear();
        decode_pcm_frames_to_mono(&mut out, &f32_non_finite, 2, 2, PcmSampleEncoding::Float32);
        assert_eq!(out.len(), 2);
        assert!((out[0] - 0.5).abs() < 1e-5);
        assert_eq!(out[1], 0.0);
    }

    #[test]
    fn gsmtc_dirty_flags_merge_and_refresh_predicates() {
        let mut flags = GsmtcDirtyFlags::empty();
        assert!(flags.is_empty());
        assert!(!flags.needs_rebind_session());
        assert!(!flags.needs_media_properties());

        // PlaybackInfo and Timeline alone never trigger TryGetMediaPropertiesAsync.
        flags.merge(GsmtcDirtyFlags::playback_info());
        flags.merge(GsmtcDirtyFlags::timeline());
        assert!(!flags.is_empty());
        assert!(!flags.needs_rebind_session());
        assert!(!flags.needs_media_properties());

        // MediaPropertiesChanged triggers media properties without rebinding the session.
        flags.merge(GsmtcDirtyFlags::media_props());
        assert!(!flags.needs_rebind_session());
        assert!(flags.needs_media_properties());

        // CurrentSessionChanged triggers both session rebind and media properties.
        let mut session_only = GsmtcDirtyFlags::empty();
        session_only.merge(GsmtcDirtyFlags::session());
        assert!(session_only.needs_rebind_session());
        assert!(session_only.needs_media_properties());

        let taken = flags.take();
        assert!(flags.is_empty());
        assert!(taken.media_props && taken.playback_info && taken.timeline && !taken.session);

        let all = GsmtcDirtyFlags::all();
        assert!(all.needs_rebind_session() && all.needs_media_properties());
    }

    #[test]
    fn gsmtc_signal_state_suspension_commands_and_shutdown() {
        let mut state = GsmtcSignalState::new();
        assert!(!state.suspended);
        assert!(!state.shutdown);
        assert!(state.has_pending_work());

        // Initial take drains full dirty flags.
        let initial = state.take_work();
        assert_eq!(initial.dirty, GsmtcDirtyFlags::all());
        assert!(initial.commands.is_empty());
        assert!(!state.has_pending_work());

        // While active, events and commands coalesce and mark pending work.
        assert!(!state.mark_dirty(GsmtcDirtyFlags::empty()));
        assert!(state.mark_dirty(GsmtcDirtyFlags::playback_info()));
        assert!(state.mark_dirty(GsmtcDirtyFlags::timeline()));
        assert!(state.push_command(MediaCommand::PlayPause));
        assert!(state.has_pending_work());

        // Suspending clears pending dirty flags/commands and ignores subsequent events.
        assert!(state.set_suspended(true));
        assert!(!state.set_suspended(true)); // idempotent
        assert!(!state.has_pending_work());
        assert!(!state.mark_dirty(GsmtcDirtyFlags::media_props()));
        assert!(!state.push_command(MediaCommand::Next));
        assert!(!state.has_pending_work());

        // Resuming sets full dirty flags for immediate single-wakeup resync.
        assert!(state.set_suspended(false));
        assert!(!state.set_suspended(false)); // idempotent
        assert!(state.has_pending_work());
        let resumed = state.take_work();
        assert_eq!(resumed.dirty, GsmtcDirtyFlags::all());
        assert!(resumed.commands.is_empty());

        // Commands work again once resumed.
        assert!(state.push_command(MediaCommand::Next));
        assert!(state.push_command(MediaCommand::Previous));
        let cmd_batch = state.take_work();
        assert_eq!(
            cmd_batch.commands,
            vec![MediaCommand::Next, MediaCommand::Previous]
        );

        // Shutdown always wakes and rejects new events/commands.
        state.mark_shutdown();
        assert!(state.has_pending_work());
        assert!(!state.mark_dirty(GsmtcDirtyFlags::session()));
        assert!(!state.push_command(MediaCommand::PlayPause));
    }

    #[test]
    fn gsmtc_recovery_backoff_exponential_cap_and_reset() {
        let mut backoff = GsmtcRecoveryBackoff::new();
        assert_eq!(backoff.next_delay(), Duration::from_secs(2));
        assert_eq!(backoff.next_delay(), Duration::from_secs(4));
        assert_eq!(backoff.next_delay(), Duration::from_secs(8));
        assert_eq!(backoff.next_delay(), Duration::from_secs(15));
        assert_eq!(backoff.next_delay(), Duration::from_secs(15));

        backoff.reset();
        assert_eq!(backoff.next_delay(), Duration::from_secs(2));
    }

    #[test]
    fn gsmtc_cover_retry_bounded_attempts_and_reset() {
        let t0 = Instant::now();
        let mut retry = GsmtcCoverRetry::new();
        assert!(retry.sync_track_key("app|song1|artist|album"));
        assert!(!retry.sync_track_key("app|song1|artist|album"));
        assert!(retry.can_attempt(false));
        assert!(!retry.can_attempt(true));
        assert!(retry.remaining_wait(t0).is_none());
        assert!(!retry.is_due(t0));

        // 4 failed attempts schedule bounded short retries; 5th attempt stops retrying.
        let mut now = t0;
        for attempt in 1..=5 {
            assert!(retry.can_attempt(false));
            retry.record_attempt(false, now);
            if attempt < 5 {
                let wait = retry
                    .remaining_wait(now)
                    .expect("retry should be scheduled");
                assert_eq!(wait, GsmtcCoverRetry::RETRY_DELAY);
                assert!(!retry.is_due(now));
                now += GsmtcCoverRetry::RETRY_DELAY;
                assert!(retry.is_due(now));
            } else {
                assert!(!retry.can_attempt(false));
                assert!(retry.remaining_wait(now).is_none());
                assert!(!retry.is_due(now));
            }
        }

        // Switching track resets attempts; decoding cover stops retries immediately.
        assert!(retry.sync_track_key("app|song2|artist|album"));
        assert!(retry.can_attempt(false));
        retry.record_attempt(false, now);
        assert!(retry.remaining_wait(now).is_some());
        retry.record_attempt(true, now);
        assert!(retry.remaining_wait(now).is_none());
        assert!(!retry.is_due(now + Duration::from_secs(5)));

        // Suspending clears pending retry schedule.
        assert!(retry.sync_track_key("app|song3|artist|album"));
        retry.record_attempt(false, now);
        assert!(retry.remaining_wait(now).is_some());
        retry.clear_schedule();
        assert!(retry.remaining_wait(now).is_none());
        retry.clear_all();
        assert!(retry.sync_track_key("app|song3|artist|album"));
    }

    #[test]
    fn media_provider_set_suspended_is_safe_without_runtime() {
        let provider = MediaProvider::new();
        provider.set_suspended(true);
        provider.set_suspended(false);
    }
}
