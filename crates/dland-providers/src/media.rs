//! GSMTC Media + opt-in Multi-source Lyrics + Pure-Rust 1024-point FFT / WASAPI Loopback spectrum.
//!
//! Design guarantees:
//! - Pure-Rust Radix-2 Cooley-Tukey 1024-point FFT with zero external DSP crates.
//! - WASAPI Loopback capture runs **strictly while audio is playing** (`pulse_enabled && Playing`);
//!   when paused/stopped/idle the `IAudioClient` is released and the worker sleeps on a `Condvar` (0% CPU).
//! - Online lyrics fetching (AMLL TTML / LRCLIB) is strictly opt-in (`config.lyrics_enabled == false`
//!   issues zero network requests).

use std::collections::HashMap;
use std::f32::consts::PI;
use std::sync::mpsc::{self, Receiver};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::{AppConfig, build_track_lyric_offset_key};
use dland_core::lyrics::{
    LyricLine, LyricSourceKind, has_explicit_instrumental_title, line_at, parse_lrc, present,
};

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

/// Computes 8 logarithmically spaced spectrum bar heights (`0.0..=1.0`) from mono PCM samples
/// using a Hann-windowed 1024-point Radix-2 FFT.
pub fn compute_spectrum_bars_1024(samples: &[f32], sample_rate_hz: u32) -> [f32; SPECTRUM_BARS] {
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

    // 8 logarithmic band edges from 55 Hz to min(14_000 Hz, Nyquist).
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
        // Log compression: -54 dB floor to 0 dB ceiling.
        let db = 20.0 * (blended + 1e-6).log10();
        *bar = ((db + 54.0) / 54.0).clamp(0.0, 1.0);
        lo_hz = hi_hz;
    }
    bars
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
    pub cover: Option<MediaCoverImage>,
}

impl MediaSnapshot {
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

/// Computes the combined lyric timing offset in ms (global + headphone + per-track override).
pub fn effective_lyric_offset_ms(
    cfg: &AppConfig,
    is_headphone: bool,
    track_key: Option<&str>,
) -> i64 {
    let mut total = i64::from(cfg.lyric_offset_ms);
    if is_headphone {
        total += i64::from(cfg.lyric_offset_headphone_ms);
    }
    if let Some(key) = track_key
        && let Some(&per_track) = cfg.track_lyric_offsets_ms.get(key)
    {
        total += i64::from(per_track);
    }
    total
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

pub struct MediaProvider {
    latest: Option<MediaSnapshot>,
    lyrics_cache: HashMap<String, LyricsBundle>,
    in_flight_lyric_key: Option<String>,
    lyric_rx: Option<Receiver<LyricsBundle>>,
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

impl MediaProvider {
    pub fn new() -> Self {
        Self {
            latest: None,
            lyrics_cache: HashMap::new(),
            in_flight_lyric_key: None,
            lyric_rx: None,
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

    /// Polls GSMTC session updates, playback-only WASAPI FFT bars, and opt-in lyrics worker.
    /// Returns `true` when the visual media state changed and a repaint is helpful.
    pub fn poll_updates(&mut self, cfg: &AppConfig, is_headphone: bool) -> bool {
        self.is_headphone_output = is_headphone;
        let mut dirty = false;

        #[cfg(windows)]
        if let Some(rt) = &self.runtime {
            if let Some(new_snap) = rt.take_latest_snapshot()
                && self.latest != new_snap
            {
                self.latest = new_snap;
                dirty = true;
            }
            let want_loopback = self.is_playing_visible(cfg) && cfg.pulse_enabled;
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

        // Poll in-flight lyric fetch if any.
        if let Some(rx) = &self.lyric_rx {
            match rx.try_recv() {
                Ok(bundle) => {
                    if self.lyrics_cache.len() >= 64 {
                        self.lyrics_cache.clear();
                    }
                    self.lyrics_cache.insert(bundle.track_key.clone(), bundle);
                    self.lyric_rx = None;
                    self.in_flight_lyric_key = None;
                    dirty = true;
                }
                Err(mpsc::TryRecvError::Empty) => {}
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.lyric_rx = None;
                    self.in_flight_lyric_key = None;
                }
            }
        }

        // Opt-in lyrics trigger (strictly zero HTTP requests when `lyrics_enabled == false`).
        if cfg.lyrics_enabled
            && cfg.media_enabled
            && let Some(snap) = &self.latest
            && !(cfg.ignore_browser_media && snap.is_browser_source())
            && let Some(key) = snap.track_key()
            && !self.lyrics_cache.contains_key(&key)
            && self.in_flight_lyric_key.as_deref() != Some(key.as_str())
            && !has_explicit_instrumental_title(&snap.title)
        {
            #[cfg(windows)]
            {
                let title = snap.title.clone();
                let artist = snap.artist.clone();
                let duration_secs = (snap.duration_ms / 1000).max(0);
                let use_amll = cfg.lyrics_use_amll_ttml;
                let use_lrclib = cfg.lyrics_use_lrclib;
                let key_clone = key.clone();
                let (tx, rx) = mpsc::channel();
                self.in_flight_lyric_key = Some(key);
                self.lyric_rx = Some(rx);
                let _ = std::thread::Builder::new()
                    .name("dland-lyrics".into())
                    .spawn(move || {
                        let bundle = win32::fetch_lyrics_blocking(
                            key_clone,
                            &title,
                            &artist,
                            duration_secs,
                            use_amll,
                            use_lrclib,
                        );
                        let _ = tx.send(bundle);
                    });
            }
        }

        dirty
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
        let pos_ms = snap
            .interpolated_position_ms(now_unix_ms)
            .saturating_add(offset);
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

        let title = lyric_main.unwrap_or_else(|| snap.title.clone());
        let subtitle = lyric_sub.or_else(|| {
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
            lyric: if snap.playback == MediaPlaybackState::Playing {
                self.current_lyric_pair(cfg, now_unix_ms).0
            } else {
                None
            },
            lyric_sub: if snap.playback == MediaPlaybackState::Playing {
                self.current_lyric_pair(cfg, now_unix_ms).1
            } else {
                None
            },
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

#[cfg(windows)]
pub mod win32 {
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Condvar, Mutex, mpsc};
    use std::time::{Duration, SystemTime, UNIX_EPOCH};

    use dland_core::lyrics::{LyricSourceKind, attach_aligned_translations, parse_ttml};
    use windows::Media::Control::{
        GlobalSystemMediaTransportControlsSessionManager,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus,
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
        FFT_SIZE, LyricsBundle, MediaCommand, MediaCoverImage, MediaPlaybackState, MediaSnapshot,
        SPECTRUM_BARS, build_cover_thumbnail, compute_spectrum_bars_1024, parse_lrclib_json,
    };
    use crate::http::{url_encode_component, win32::http_get_text};

    const WAVE_FORMAT_PCM: u16 = 1;
    const WAVE_FORMAT_IEEE_FLOAT: u16 = 3;
    const WAVE_FORMAT_EXTENSIBLE: u16 = 0xFFFE;

    pub struct MediaRuntime {
        shutdown: Arc<AtomicBool>,
        loopback_active: Arc<(Mutex<bool>, Condvar)>,
        cmd_tx: mpsc::Sender<MediaCommand>,
        latest_snapshot: Arc<Mutex<Option<Option<MediaSnapshot>>>>,
        latest_bars: Arc<Mutex<Option<[f32; SPECTRUM_BARS]>>>,
        gsmtc_thread: Option<std::thread::JoinHandle<()>>,
        wasapi_thread: Option<std::thread::JoinHandle<()>>,
    }

    impl MediaRuntime {
        pub fn start() -> Self {
            let shutdown = Arc::new(AtomicBool::new(false));
            let loopback_active = Arc::new((Mutex::new(false), Condvar::new()));
            let (cmd_tx, cmd_rx) = mpsc::channel();
            let latest_snapshot = Arc::new(Mutex::new(None));
            let latest_bars = Arc::new(Mutex::new(None));

            let s1 = Arc::clone(&shutdown);
            let snap_slot = Arc::clone(&latest_snapshot);
            let gsmtc_thread = std::thread::Builder::new()
                .name("dland-gsmtc".into())
                .spawn(move || gsmtc_worker_loop(s1, cmd_rx, snap_slot))
                .ok();

            let s2 = Arc::clone(&shutdown);
            let lb_state = Arc::clone(&loopback_active);
            let bars_slot = Arc::clone(&latest_bars);
            let wasapi_thread = std::thread::Builder::new()
                .name("dland-wasapi-fft".into())
                .spawn(move || wasapi_loopback_worker(s2, lb_state, bars_slot))
                .ok();

            Self {
                shutdown,
                loopback_active,
                cmd_tx,
                latest_snapshot,
                latest_bars,
                gsmtc_thread,
                wasapi_thread,
            }
        }

        pub fn send_command(&self, cmd: MediaCommand) {
            let _ = self.cmd_tx.send(cmd);
        }

        pub fn set_loopback_active(&self, active: bool) {
            let (lock, cvar) = &*self.loopback_active;
            if let Ok(mut guard) = lock.lock()
                && *guard != active
            {
                *guard = active;
                cvar.notify_all();
            }
        }

        pub fn take_latest_snapshot(&self) -> Option<Option<MediaSnapshot>> {
            self.latest_snapshot.lock().ok()?.take()
        }

        pub fn take_spectrum_bars(&self) -> Option<[f32; SPECTRUM_BARS]> {
            self.latest_bars.lock().ok()?.take()
        }

        pub fn stop(mut self) {
            self.shutdown.store(true, Ordering::SeqCst);
            let (lock, cvar) = &*self.loopback_active;
            if let Ok(mut guard) = lock.lock() {
                *guard = false;
                cvar.notify_all();
            }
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
            self.shutdown.store(true, Ordering::SeqCst);
            let (lock, cvar) = &*self.loopback_active;
            if let Ok(mut guard) = lock.lock() {
                *guard = false;
                cvar.notify_all();
            }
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

    fn gsmtc_worker_loop(
        shutdown: Arc<AtomicBool>,
        cmd_rx: mpsc::Receiver<MediaCommand>,
        out_slot: Arc<Mutex<Option<Option<MediaSnapshot>>>>,
    ) {
        let ro_ok = unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_ok();
        let _ro = RoInitGuard(ro_ok);

        let mut cached_cover_key = String::new();
        let mut cached_cover: Option<MediaCoverImage> = None;

        while !shutdown.load(Ordering::Relaxed) {
            let mgr = GlobalSystemMediaTransportControlsSessionManager::RequestAsync()
                .ok()
                .and_then(|op| op.join().ok());

            if let Some(mgr) = mgr {
                // Process any queued transport commands immediately.
                while let Ok(cmd) = cmd_rx.try_recv() {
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

                let snap = read_current_session(&mgr, &mut cached_cover_key, &mut cached_cover);
                let is_playing = snap
                    .as_ref()
                    .is_some_and(|s| s.playback == MediaPlaybackState::Playing);
                if let Ok(mut guard) = out_slot.lock() {
                    *guard = Some(snap);
                }

                let wait_ms = if is_playing { 450 } else { 1_100 };
                if let Ok(cmd) = cmd_rx.recv_timeout(Duration::from_millis(wait_ms))
                    && let Ok(session) = mgr.GetCurrentSession()
                {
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
            } else {
                let _ = cmd_rx.recv_timeout(Duration::from_millis(1_500));
            }
        }
    }

    fn read_current_session(
        mgr: &GlobalSystemMediaTransportControlsSessionManager,
        cached_cover_key: &mut String,
        cached_cover: &mut Option<MediaCoverImage>,
    ) -> Option<MediaSnapshot> {
        let session = mgr.GetCurrentSession().ok()?;
        let info = session.GetPlaybackInfo().ok()?;
        let status = info.PlaybackStatus().ok()?;
        let playback = match status {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing => {
                MediaPlaybackState::Playing
            }
            GlobalSystemMediaTransportControlsSessionPlaybackStatus::Paused => {
                MediaPlaybackState::Paused
            }
            _ => MediaPlaybackState::Stopped,
        };

        let props = session.TryGetMediaPropertiesAsync().ok()?.join().ok()?;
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

        let (position_ms, duration_ms) = session
            .GetTimelineProperties()
            .ok()
            .map(|tl| {
                let pos = tl.Position().map(|ts| ts.Duration / 10_000).unwrap_or(0);
                let end = tl.EndTime().map(|ts| ts.Duration / 10_000).unwrap_or(0);
                (pos.max(0), end.max(0))
            })
            .unwrap_or((0, 0));

        let cover_key = format!("{source_app_id}|{title}|{artist}|{album}");
        if *cached_cover_key != cover_key {
            *cached_cover_key = cover_key;
            *cached_cover = props
                .Thumbnail()
                .ok()
                .and_then(|thumb| decode_thumbnail_stream(&thumb));
        }

        Some(MediaSnapshot {
            title,
            artist,
            album,
            source_app_id,
            playback,
            position_ms,
            duration_ms,
            captured_unix_ms: now_unix_ms(),
            cover: cached_cover.clone(),
        })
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

    /// Playback-only WASAPI Loopback worker: sleeps on Condvar at 0% CPU when not playing.
    fn wasapi_loopback_worker(
        shutdown: Arc<AtomicBool>,
        loopback_active: Arc<(Mutex<bool>, Condvar)>,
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
            run_loopback_session(&shutdown, &loopback_active, &out_bars);
            // Brief cool-down if device changed or failed before retrying while active.
            if !shutdown.load(Ordering::Relaxed) {
                std::thread::sleep(Duration::from_millis(250));
            }
        }
    }

    fn run_loopback_session(
        shutdown: &AtomicBool,
        loopback_active: &(Mutex<bool>, Condvar),
        out_bars: &Mutex<Option<[f32; SPECTRUM_BARS]>>,
    ) {
        let enumerator: IMMDeviceEnumerator =
            match unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) } {
                Ok(e) => e,
                Err(_) => return,
            };
        let device = match unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) } {
            Ok(d) => d,
            Err(_) => return,
        };
        let client: IAudioClient = match unsafe { device.Activate(CLSCTX_ALL, None) } {
            Ok(c) => c,
            Err(_) => return,
        };
        let fmt_ptr: *mut WAVEFORMATEX = match unsafe { client.GetMixFormat() } {
            Ok(p) if !p.is_null() => p,
            _ => return,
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
        let channels = fmt.nChannels.max(1) as usize;
        let sample_rate = fmt.nSamplesPerSec.max(8_000);
        let bits = fmt.wBitsPerSample;
        let format_tag = fmt.wFormatTag;

        // 50ms buffer duration in 100-ns units.
        if unsafe {
            client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK,
                500_000,
                0,
                fmt_ptr,
                None,
            )
        }
        .is_err()
        {
            return;
        }

        let capture: IAudioCaptureClient = match unsafe { client.GetService() } {
            Ok(c) => c,
            Err(_) => return,
        };
        if unsafe { client.Start() }.is_err() {
            return;
        }

        let mut ring = Vec::with_capacity(FFT_SIZE * 2);
        while !shutdown.load(Ordering::Relaxed) {
            let still_active = loopback_active.0.lock().map(|g| *g).unwrap_or(false);
            if !still_active {
                break;
            }

            let mut packet_frames = unsafe { capture.GetNextPacketSize() }.unwrap_or(0);
            if packet_frames == 0 {
                std::thread::sleep(Duration::from_millis(16));
                continue;
            }

            while packet_frames > 0 {
                let mut data_ptr: *mut u8 = std::ptr::null_mut();
                let mut frames_read = 0u32;
                let mut flags = 0u32;
                let hr = unsafe {
                    capture.GetBuffer(&mut data_ptr, &mut frames_read, &mut flags, None, None)
                };
                if hr.is_err() {
                    break;
                }

                let is_silent = (flags & 0x2) != 0; // AUDCLNT_BUFFERFLAGS_SILENT
                if is_silent || data_ptr.is_null() {
                    ring.resize(ring.len() + frames_read as usize, 0.0);
                } else {
                    append_mono_pcm(
                        &mut ring,
                        data_ptr,
                        frames_read as usize,
                        channels,
                        bits,
                        format_tag,
                    );
                }

                let _ = unsafe { capture.ReleaseBuffer(frames_read) };
                packet_frames = unsafe { capture.GetNextPacketSize() }.unwrap_or(0);
            }

            if ring.len() >= FFT_SIZE {
                let start = ring.len() - FFT_SIZE;
                let bars = compute_spectrum_bars_1024(&ring[start..], sample_rate);
                if let Ok(mut guard) = out_bars.lock() {
                    *guard = Some(bars);
                }
                if ring.len() > FFT_SIZE * 2 {
                    ring.drain(..ring.len() - FFT_SIZE);
                }
            }
        }

        let _ = unsafe { client.Stop() };
    }

    fn append_mono_pcm(
        out: &mut Vec<f32>,
        data_ptr: *const u8,
        frames: usize,
        channels: usize,
        bits: u16,
        format_tag: u16,
    ) {
        let is_float = format_tag == WAVE_FORMAT_IEEE_FLOAT
            || (format_tag == WAVE_FORMAT_EXTENSIBLE && bits == 32);
        if is_float && bits == 32 {
            let total_samples = frames * channels;
            let bytes = unsafe { std::slice::from_raw_parts(data_ptr, total_samples * 4) };
            for f in 0..frames {
                let mut acc = 0.0f32;
                for c in 0..channels {
                    let idx = (f * channels + c) * 4;
                    let sample = f32::from_le_bytes([
                        bytes[idx],
                        bytes[idx + 1],
                        bytes[idx + 2],
                        bytes[idx + 3],
                    ]);
                    acc += sample;
                }
                out.push(acc / channels as f32);
            }
        } else if (format_tag == WAVE_FORMAT_PCM || format_tag == WAVE_FORMAT_EXTENSIBLE)
            && bits == 16
        {
            let total_samples = frames * channels;
            let bytes = unsafe { std::slice::from_raw_parts(data_ptr, total_samples * 2) };
            for f in 0..frames {
                let mut acc = 0.0f32;
                for c in 0..channels {
                    let idx = (f * channels + c) * 2;
                    let sample = i16::from_le_bytes([bytes[idx], bytes[idx + 1]]) as f32 / 32768.0;
                    acc += sample;
                }
                out.push(acc / channels as f32);
            }
        }
    }

    /// Opt-in multi-source lyric fetcher (LRCLIB + AMLL TTML enrichment with MAD-gated translation alignment).
    pub fn fetch_lyrics_blocking(
        track_key: String,
        title: &str,
        artist: &str,
        duration_secs: i64,
        use_amll: bool,
        use_lrclib: bool,
    ) -> LyricsBundle {
        let mut lrclib_lines = Vec::new();
        if use_lrclib && !title.trim().is_empty() {
            let t_enc = url_encode_component(title.trim());
            let a_enc = url_encode_component(artist.trim());
            let mut url =
                format!("https://lrclib.net/api/get?track_name={t_enc}&artist_name={a_enc}");
            if duration_secs > 10 {
                url.push_str(&format!("&duration={duration_secs}"));
            }
            if let Ok(body) = http_get_text(&url, 5_000) {
                lrclib_lines = parse_lrclib_json(&body);
            }
            if lrclib_lines.is_empty() {
                let search_url = format!("https://lrclib.net/api/search?q={t_enc}%20{a_enc}");
                if let Ok(body) = http_get_text(&search_url, 5_000) {
                    lrclib_lines = parse_lrclib_json(&body);
                }
            }
        }

        // Optional AMLL TTML direct lookup if title carries a known numeric track ID or raw TTML mirror.
        let mut amll_lines = Vec::new();
        if use_amll && !title.trim().is_empty() {
            let q = url_encode_component(&format!("{} {}", title.trim(), artist.trim()));
            let index_url = format!(
                "https://raw.githubusercontent.com/Steve-xmh/amll-ttml-db/main/metadata/raw-lyrics-index.jsonl?q={q}"
            );
            // Lightweight guard: only parse if response starts with TTML XML (`<tt`).
            if let Ok(body) = http_get_text(&index_url, 3_500)
                && body.trim_start().starts_with("<tt")
            {
                amll_lines = parse_ttml(&body);
            }
        }

        if !amll_lines.is_empty() {
            if !lrclib_lines.is_empty() {
                let (merged, _) = attach_aligned_translations(&amll_lines, &lrclib_lines);
                return LyricsBundle {
                    track_key,
                    source: LyricSourceKind::AmllTtml,
                    lines: merged,
                };
            }
            return LyricsBundle {
                track_key,
                source: LyricSourceKind::AmllTtml,
                lines: amll_lines,
            };
        }

        if !lrclib_lines.is_empty() {
            return LyricsBundle {
                track_key,
                source: LyricSourceKind::Lrclib,
                lines: lrclib_lines,
            };
        }

        LyricsBundle {
            track_key,
            source: LyricSourceKind::None,
            lines: Vec::new(),
        }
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

    #[test]
    fn media_provider_lyric_offsets_and_browser_filter() {
        let mut cfg = AppConfig {
            lyrics_enabled: true,
            lyric_offset_ms: 100,
            lyric_offset_headphone_ms: 150,
            ..Default::default()
        };

        let snap = MediaSnapshot {
            title: "Qing Tian".into(),
            artist: "Jay Chou".into(),
            album: "Ye Hui Mei".into(),
            source_app_id: "Spotify.exe".into(),
            playback: MediaPlaybackState::Playing,
            position_ms: 4_800,
            duration_ms: 269_000,
            captured_unix_ms: 10_000,
            cover: None,
        };
        let key = snap.track_key().unwrap();
        cfg.track_lyric_offsets_ms.insert(key.clone(), 50);

        // Total offset when on headphones: 100 + 150 + 50 = 300ms -> 4800 + 300 = 5100ms.
        assert_eq!(effective_lyric_offset_ms(&cfg, true, Some(&key)), 300);

        let mut provider = MediaProvider::new();
        provider.set_snapshot(Some(snap));
        provider.set_lyrics_bundle(LyricsBundle {
            track_key: key,
            source: LyricSourceKind::Lrclib,
            lines: parse_lrc(
                "[00:05.00]故事的小黄花\n",
                Some("[00:05.00]Little yellow flower\n"),
            ),
        });
        provider.poll_updates(&cfg, true);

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
    fn parses_lrclib_object_and_array_and_extracts_accent() {
        let json = r#"{"syncedLyrics":"[00:02.00]Hello\n[00:04.00]World"}"#;
        let lines = parse_lrclib_json(json);
        assert_eq!(lines.len(), 2);
        assert_eq!(lines[0].text, "Hello");

        // 4x4 coral-red BGRA image
        let mut bgra = Vec::with_capacity(16 * 4);
        for _ in 0..16 {
            bgra.extend_from_slice(&[60, 80, 230, 255]);
        }
        let thumb = build_cover_thumbnail(4, 4, &bgra, 96).unwrap();
        assert_eq!(thumb.width, 4);
        assert_eq!(thumb.accent_argb, 0xFFE6503C);
    }
}
