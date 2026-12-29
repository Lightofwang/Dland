//! Native Win32 + DirectComposition Dynamic Island window and event loop (M1.5).

use std::cell::RefCell;
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::Arc;
use std::time::Instant;

use dland_capture::beautify::BeautifyPreset;
use dland_capture::compositor::downscale_bgra_box;
use dland_capture::export::win32::{
    copy_image_to_clipboard, decode_image_wic, read_image_from_clipboard, start_file_drag_out,
};
use dland_capture::export::write_file_atomic;
use dland_capture::overlay::{capture_repeat_last_region, run_screenshot_session};
use dland_capture::pin::win32::PinManager;
use dland_capture::{CaptureResult, ScreenshotOutcome};
use dland_core::activity::{ActivityPriority, ActivitySet, IslandActivity};
use dland_core::agy::{
    AgyContextCategoryKind, AgyContextTone, AgyQuotaTone, format_tokens, shorten_model_name,
};
use dland_core::annotation::{RectI32, Rgba};
use dland_core::centering::{calculate_island_window_rect, select_target_monitor};
use dland_core::config::{AppConfig, MonitorTargetMode, SurfaceThemeMode, UiLanguage};
use dland_core::contrast::{ContrastHysteresisState, DEFAULT_DEBOUNCE_SAMPLES};
use dland_core::fly_in::{FlyInAnimation, FlyInKind};
use dland_core::hotkey::{
    HOTKEY_VERIFY_TIMEOUT_MS, HotkeyBinding, HotkeyKind, select_verifiable_hotkey,
};
use dland_core::island_state::{
    DOT_WIDTH, IslandAnimator, IslandHitRegion, IslandVisualState, PILL_MIN_WIDTH,
    WINDOW_WIDTH_BASE,
};
use dland_core::rolling_clock::RollingClockState;
use dland_core::scheduler::ActivityScheduler;
use dland_core::squircle::{PointF64, RectF64, dot_sensor_rect};
use dland_core::storage_pager::{
    StoragePager, StoragePanelKind, StoragePanelPagers, WheelAxis,
    should_route_wheel_to_storage_panel,
};
use dland_core::toolbar::resolve_visible;
use dland_providers::IslandProvider;
use dland_providers::agy_monitor::{AgyMonitorProvider, format_reset_countdown};
use dland_providers::clipboard::{self, ShelfStore};
use dland_providers::clock::{ClockProvider, sample_local_clock};
use dland_providers::media::{MediaCommand, MediaPlaybackState, MediaProvider};
use dland_providers::network::NetworkProvider;
use dland_providers::network::win32::NetworkWatcher;
use dland_providers::power::PowerProvider;
use dland_providers::privacy::PrivacyProvider;
use dland_providers::privacy::win32::PrivacyWatcher;
use dland_providers::side_alerts::SideAlertsProvider;
use dland_providers::usb::UsbProvider;
use dland_providers::volume::win32::VolumeWatcher;
use dland_providers::volume::{AudioOutputDevice, VolumeProvider, is_headphone_device_name};
use dland_providers::weather::WeatherProvider;
use dland_render::dcomp_backend::DCompRenderer;
use dland_render::fly_in_overlay::FlyInOverlaySurface;
use dland_render::{
    AgyContextSliceRender, AgyPoolRenderRow, AgyRenderView, ExpandedClockView, IslandFrameState,
    MediaRenderView, PowerRenderView, PrivacyDotsView, RenderBackend, RenderError,
    SCREENSHOT_GALLERY_VISIBLE_CARDS, SHELF_VISIBLE_ROWS, ScreenshotGalleryItem,
    ScreenshotGalleryView, ShelfRenderItem, ShelfRenderView, ThemePalette, ThumbnailPreview,
    ToolbarButtonState, ToolbarRenderState, WeatherRenderView, compute_agy_context_slice_fractions,
    compute_media_controls_layout, compute_screenshot_gallery_layout, compute_shelf_panel_layout,
};
use dland_settings::SettingsSideEffect;
use dland_settings::webview2_host::{SettingsWindowHost, WM_SETTINGS_EVENT};
use dland_win32::Win32Error;
use dland_win32::autostart;
use dland_win32::backdrop::AsyncBackdropSampler;
use dland_win32::dpi::{enumerate_monitors, get_cursor_pos, is_reduced_motion_enabled};
use dland_win32::fullscreen::{ForegroundEventHook, should_yield_to_fullscreen};
use dland_win32::hotkey::{HotkeyDispatch, HotkeyManager};
use dland_win32::region::{RegionShapePx, apply_window_region};
use dland_win32::single_instance::activate_message_id;
use dland_win32::tray::{
    TrayCommand, TrayIconHost, WM_TRAYICON, load_app_icon, show_context_menu,
    taskbar_created_message_id,
};
use windows::Win32::Foundation::{
    HWND, LPARAM, LRESULT, POINT, WAIT_OBJECT_0, WAIT_TIMEOUT, WPARAM,
};
use windows::Win32::Graphics::Gdi::ScreenToClient;
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::SystemServices::MK_LBUTTON;
use windows::Win32::UI::Input::KeyboardAndMouse::{
    ReleaseCapture, SetCapture, TME_LEAVE, TRACKMOUSEEVENT, TrackMouseEvent,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GWLP_USERDATA, GetMessageW,
    GetWindowLongPtrW, HTCLIENT, HTTRANSPARENT, HWND_TOPMOST, IDC_ARROW, KillTimer, LoadCursorW,
    MSG, MWMO_INPUTAVAILABLE, MsgWaitForMultipleObjectsEx, PM_REMOVE, PeekMessageW,
    PostQuitMessage, QS_ALLINPUT, RegisterClassExW, SW_HIDE, SW_SHOWNOACTIVATE, SWP_NOACTIVATE,
    SWP_NOMOVE, SWP_NOSIZE, SetTimer, SetWindowLongPtrW, SetWindowPos, ShowWindow,
    TranslateMessage, WM_APP, WM_CANCELMODE, WM_CAPTURECHANGED, WM_DESTROY, WM_DISPLAYCHANGE,
    WM_DPICHANGED, WM_HOTKEY, WM_LBUTTONDBLCLK, WM_LBUTTONDOWN, WM_LBUTTONUP, WM_MOUSEMOVE,
    WM_NCHITTEST, WM_QUIT, WM_RBUTTONUP, WM_SETTINGCHANGE, WM_TIMER, WNDCLASSEXW, WS_EX_NOACTIVATE,
    WS_EX_NOREDIRECTIONBITMAP, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT, WS_POPUP,
};
use windows::core::w;

use crate::drop_target::{
    DropTargetHost, WM_ISLAND_DRAG_ENTER, WM_ISLAND_DRAG_LEAVE, WM_ISLAND_FILES_DROPPED,
};

pub const ISLAND_WINDOW_CLASS: &str = "DLAND_ISLAND_WND";

const WM_MOUSELEAVE: u32 = 0x02A3;
const WM_MOUSEWHEEL: u32 = 0x020A;
const WM_MOUSEHWHEEL: u32 = 0x020E;
const WM_DEVICECHANGE: u32 = 0x0219;
const WM_CLIPBOARDUPDATE: u32 = 0x031D;
const WM_FOREGROUND_CHANGED: u32 = WM_APP + 102;
const WM_PROVIDER_VOLUME: u32 = WM_APP + 150;
const WM_PROVIDER_PRIVACY: u32 = WM_APP + 151;
const WM_PROVIDER_NETWORK: u32 = WM_APP + 152;
const WM_BACKDROP_LUMINANCE: u32 = WM_APP + 153;

const TIMER_CLOCK: usize = 2;
const TIMER_CONTRAST: usize = 3;
const TIMER_FOLLOW_CURSOR: usize = 5;
const TIMER_LEAVE_GRACE: usize = 6;
const TIMER_EXPIRY: usize = 7;
const TIMER_SHOT_COUNTDOWN: usize = 8;
const TIMER_SPECTRUM: usize = 9;
const TIMER_SHELF_EXPIRY: usize = 10;

const CLOCK_INTERVAL_MS: u32 = 1_000;
const CONTRAST_INTERVAL_MS: u32 = 900;
const CONTRAST_FAST_INTERVAL_MS: u32 = 180;
const FOLLOW_CURSOR_INTERVAL_MS: u32 = 300;
const LEAVE_GRACE_MS: u32 = 150;
const SPECTRUM_INTERVAL_MS: u32 = 40;
const MAX_SHELF_TIMER_MS: u32 = 0x7FFF_FFFF;
const FRAME_WAIT_FALLBACK_MS: u32 = 8;
const REGION_AA_PAD_PX: i32 = 3;
const EXPANDED_DEFAULT_WIDTH_DIP: f64 = 420.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
enum ExpandedPanel {
    #[default]
    Auto,
    Clock,
    Media,
    Screenshots,
    ShelfClipboard,
    ShelfFiles,
    Weather,
    Power,
    AgyQuota,
}

#[derive(Debug, Clone)]
enum PendingClickAction {
    ToggleExpand,
    CopyScreenshot(PathBuf),
    OpenFile(PathBuf),
}

struct ActiveFlyIn {
    hwnd: HWND,
    surface: Option<FlyInOverlaySurface>,
    anim: FlyInAnimation,
}

impl Drop for ActiveFlyIn {
    fn drop(&mut self) {
        // Release DirectComposition target before destroying the overlay HWND.
        self.surface = None;
        if !self.hwnd.is_invalid() {
            unsafe {
                let _ = DestroyWindow(self.hwnd);
            }
        }
    }
}

#[derive(Default)]
struct PendingActions {
    move_pos: Option<RectI32>,
    raise_topmost: bool,
    show_window: Option<bool>,
    region: Option<Vec<RegionShapePx>>,
    destroy_window: bool,
    open_tray_menu: Option<(AppConfig, bool, usize)>,
    open_settings: bool,
    launch_screenshot: bool,
    launch_repeat_screenshot: Option<RectI32>,
    pin_clipboard: bool,
    set_capture: bool,
    release_capture: bool,
    start_drag_file: Option<PathBuf>,
    timers_to_set: Vec<(usize, u32)>,
    timers_to_kill: Vec<usize>,
}

struct IslandHost {
    hwnd: HWND,
    activate_msg: u32,
    taskbar_created_msg: u32,
    state: RefCell<IslandAppState>,
}

impl IslandHost {
    fn execute_actions(&self, actions: PendingActions) {
        if actions.release_capture {
            let _ = unsafe { ReleaseCapture() };
        }
        if actions.set_capture {
            let _ = unsafe { SetCapture(self.hwnd) };
        }
        for id in actions.timers_to_kill {
            unsafe {
                let _ = KillTimer(Some(self.hwnd), id);
            }
        }
        for (id, ms) in actions.timers_to_set {
            unsafe {
                let _ = SetTimer(Some(self.hwnd), id, ms.max(10), None);
            }
        }
        if let Some(rect) = actions.move_pos {
            let _ = unsafe {
                SetWindowPos(
                    self.hwnd,
                    Some(HWND_TOPMOST),
                    rect.x,
                    rect.y,
                    rect.width,
                    rect.height,
                    SWP_NOACTIVATE,
                )
            };
        } else if actions.raise_topmost {
            let _ = unsafe {
                SetWindowPos(
                    self.hwnd,
                    Some(HWND_TOPMOST),
                    0,
                    0,
                    0,
                    0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE,
                )
            };
        }
        if let Some(shapes) = actions.region {
            let _ = apply_window_region(self.hwnd, &shapes);
        }
        if let Some(show) = actions.show_window {
            let _ =
                unsafe { ShowWindow(self.hwnd, if show { SW_SHOWNOACTIVATE } else { SW_HIDE }) };
        }
        if let Some((cfg_snap, is_hidden, pin_count)) = actions.open_tray_menu
            && let Some(cmd) = show_context_menu(&cfg_snap, is_hidden, pin_count)
        {
            let follow_up = {
                if let Ok(mut st) = self.state.try_borrow_mut() {
                    let mut next = PendingActions::default();
                    st.handle_tray_command(cmd, &mut next);
                    Some(next)
                } else {
                    None
                }
            };
            if let Some(next) = follow_up {
                self.execute_actions(next);
            }
        }
        if actions.open_settings
            && let Ok(mut st) = self.state.try_borrow_mut()
        {
            let cfg_snap = st.config.clone();
            let auto = autostart::is_enabled();
            let _ = st.settings_host.open_or_focus(
                self.hwnd,
                &cfg_snap,
                auto,
                env!("CARGO_PKG_VERSION"),
            );
        }
        if actions.launch_screenshot {
            self.run_screenshot_flow();
        }
        if let Some(last_region) = actions.launch_repeat_screenshot {
            self.run_repeat_screenshot_flow(last_region);
        }
        if actions.pin_clipboard {
            self.run_pin_clipboard_flow();
        }
        if let Some(drag_path) = actions.start_drag_file {
            // Release our Win32 mouse capture before OLE DoDragDrop takes over.
            let _ = unsafe { ReleaseCapture() };
            let _ = start_file_drag_out(self.hwnd, &drag_path);
        }
        if actions.destroy_window {
            unsafe {
                let _ = DestroyWindow(self.hwnd);
            }
        }
    }

    fn run_screenshot_flow(&self) {
        let capture_params = {
            if let Ok(mut st) = self.state.try_borrow_mut() {
                if st.is_capturing {
                    None
                } else {
                    st.is_capturing = true;
                    Some((
                        st.config.screenshot.clone(),
                        st.config.language,
                        st.is_hidden,
                        st.is_yielding_fullscreen,
                    ))
                }
            } else {
                None
            }
        };
        let Some((shot_cfg, lang, was_hidden, was_yielding)) = capture_params else {
            return;
        };

        let hid_for_capture = !shot_cfg.include_island && !was_hidden && !was_yielding;
        if hid_for_capture {
            unsafe {
                let _ = ShowWindow(self.hwnd, SW_HIDE);
            }
            // Brief frame settle so DWM removes the island before DXGI captures the desktop.
            std::thread::sleep(std::time::Duration::from_millis(35));
        }

        let monitors = enumerate_monitors();
        let outcome = run_screenshot_session(&monitors, &shot_cfg, lang, &[self.hwnd]);

        let follow_up = {
            if let Ok(mut st) = self.state.try_borrow_mut() {
                st.is_capturing = false;
                let mut next = PendingActions::default();
                if hid_for_capture && !st.is_hidden && !st.is_yielding_fullscreen {
                    next.show_window = Some(true);
                }
                match outcome {
                    Ok(result) => st.handle_screenshot_outcome(result, &mut next),
                    Err(_) => {
                        let msg = match st.config.language {
                            UiLanguage::Zh => "截图初始化失败",
                            UiLanguage::En => "Screenshot capture failed",
                        };
                        st.show_transient_notice("shot:err", "\u{E7BA}", msg, &mut next);
                    }
                }
                Some(next)
            } else {
                None
            }
        };
        if let Some(next) = follow_up {
            self.execute_actions(next);
        }
    }

    fn run_repeat_screenshot_flow(&self, last_region: RectI32) {
        let capture_params = {
            if let Ok(mut st) = self.state.try_borrow_mut() {
                if st.is_capturing {
                    None
                } else {
                    st.is_capturing = true;
                    Some((
                        st.config.screenshot.clone(),
                        st.is_hidden,
                        st.is_yielding_fullscreen,
                    ))
                }
            } else {
                None
            }
        };
        let Some((shot_cfg, was_hidden, was_yielding)) = capture_params else {
            return;
        };

        let hid_for_capture = !shot_cfg.include_island && !was_hidden && !was_yielding;
        if hid_for_capture {
            unsafe {
                let _ = ShowWindow(self.hwnd, SW_HIDE);
            }
            std::thread::sleep(std::time::Duration::from_millis(35));
        }

        let monitors = enumerate_monitors();
        let outcome =
            capture_repeat_last_region(&monitors, last_region, &shot_cfg, Some(self.hwnd));

        let follow_up = {
            if let Ok(mut st) = self.state.try_borrow_mut() {
                st.is_capturing = false;
                let mut next = PendingActions::default();
                if hid_for_capture && !st.is_hidden && !st.is_yielding_fullscreen {
                    next.show_window = Some(true);
                }
                match outcome {
                    Ok(result) => st.handle_screenshot_outcome(result, &mut next),
                    Err(_) => {
                        let msg = match st.config.language {
                            UiLanguage::Zh => "重复上次区域失败",
                            UiLanguage::En => "Repeat last region failed",
                        };
                        st.show_transient_notice("shot:repeat:err", "\u{E7BA}", msg, &mut next);
                    }
                }
                Some(next)
            } else {
                None
            }
        };
        if let Some(next) = follow_up {
            self.execute_actions(next);
        }
    }

    fn run_pin_clipboard_flow(&self) {
        let img = read_image_from_clipboard(Some(self.hwnd));
        let cursor = get_cursor_pos().unwrap_or((160, 160));
        let monitors = enumerate_monitors();
        let target_work = monitors
            .iter()
            .find(|m| m.monitor_rect.contains(cursor.0, cursor.1))
            .or_else(|| monitors.iter().find(|m| m.is_primary))
            .or_else(|| monitors.first())
            .map(|m| m.work_rect);

        let follow_up = {
            if let Ok(mut st) = self.state.try_borrow_mut() {
                let mut next = PendingActions::default();
                match img {
                    Ok((w, h, bgra)) => {
                        let (win_w, win_h) =
                            dland_capture::pin::PinWindowState::default().scaled_size_px(w, h);
                        let raw_x = cursor.0 - win_w / 2;
                        let raw_y = cursor.1 - win_h / 2;
                        let (px, py) = if let Some(work) = target_work {
                            let max_x = work.right().saturating_sub(win_w).max(work.x);
                            let max_y = work.bottom().saturating_sub(win_h).max(work.y);
                            (raw_x.clamp(work.x, max_x), raw_y.clamp(work.y, max_y))
                        } else {
                            (raw_x, raw_y)
                        };
                        let shot_cfg = st.config.screenshot.clone();
                        let lang = st.config.language;
                        if st
                            .pins
                            .pin_image(
                                px,
                                py,
                                w,
                                h,
                                bgra,
                                false,
                                BeautifyPreset::Sunset,
                                &shot_cfg,
                                lang,
                            )
                            .is_ok()
                        {
                            let msg = match lang {
                                UiLanguage::Zh => format!("已贴图 {w}×{h}"),
                                UiLanguage::En => format!("Pinned {w}×{h}"),
                            };
                            st.show_transient_notice("shot:pin:cb", "\u{E718}", &msg, &mut next);
                        } else {
                            let msg = match lang {
                                UiLanguage::Zh => "创建贴图窗口失败",
                                UiLanguage::En => "Failed to create pin window",
                            };
                            st.show_transient_notice("shot:pin:err", "\u{E7BA}", msg, &mut next);
                        }
                    }
                    Err(_) => {
                        let msg = match st.config.language {
                            UiLanguage::Zh => "剪贴板中无可用图片",
                            UiLanguage::En => "No image in clipboard",
                        };
                        st.show_transient_notice("shot:pin:empty", "\u{E7BA}", msg, &mut next);
                    }
                }
                Some(next)
            } else {
                None
            }
        };
        if let Some(next) = follow_up {
            self.execute_actions(next);
        }
    }

    fn is_animating_and_visible(&self) -> (bool, Option<windows::Win32::Foundation::HANDLE>) {
        let Ok(st) = self.state.try_borrow() else {
            return (false, None);
        };
        if st.is_hidden || st.is_yielding_fullscreen || st.is_capturing {
            return (false, None);
        }
        let busy = st.animator.is_animating()
            || st.rolling_clock.is_animating()
            || st.active_fly_in.is_some();
        (busy, st.renderer.frame_waitable_handle())
    }

    fn tick_animation_frame(&self) {
        let actions = {
            let Ok(mut st) = self.state.try_borrow_mut() else {
                return;
            };
            if st.is_hidden || st.is_yielding_fullscreen || st.is_capturing {
                return;
            }
            let now = Instant::now();
            let dt = now.duration_since(st.last_frame).as_secs_f64();
            st.last_frame = now;
            let rm = st.reduced_motion;

            // Advance the sweeping S-curve fly-in overlay in exact frame lockstep with the island.
            let mut fly_in_impact: Option<Rgba> = None;
            let mut fly_in_done = false;
            if let Some(fly) = st.active_fly_in.as_mut() {
                if fly.anim.tick(dt) {
                    fly_in_impact = Some(fly.anim.kind.accent());
                }
                fly_in_done = fly.anim.is_finished();
            }
            if let Some(accent) = fly_in_impact {
                st.animator.trigger_absorption(accent, rm);
            }
            if let Some(fly) = st.active_fly_in.as_ref()
                && let Some(surface) = fly.surface.as_ref()
            {
                let frame = fly.anim.sample();
                let palette = st.current_palette();
                let _ = surface.render(&frame, &fly.anim.kind, &palette, &st.renderer.formats);
            }
            if fly_in_done {
                st.active_fly_in = None;
            }

            let a_busy = st.animator.tick(dt, rm);
            let c_busy = st.rolling_clock.update(dt, rm);

            let mut out = PendingActions::default();
            let _ = st.render_now();
            if !a_busy && !c_busy && st.active_fly_in.is_none() {
                st.reposition_and_resize(&mut out, false);
                st.queue_region_if_changed(&mut out);
                st.sync_poll_timers(&mut out);
            }
            out
        };
        self.execute_actions(actions);
    }
}

struct IslandAppState {
    hwnd: HWND,
    config: AppConfig,
    config_path: Option<PathBuf>,
    config_read_only: bool,
    scheduler: ActivityScheduler,
    clock: ClockProvider,
    rolling_clock: RollingClockState,
    animator: IslandAnimator,
    contrast: ContrastHysteresisState,
    backdrop: Option<AsyncBackdropSampler>,
    renderer: DCompRenderer,
    hotkeys: HotkeyManager,
    hotkeys_suspended: bool,
    tray: Option<TrayIconHost>,
    drop_target: Option<DropTargetHost>,
    _fg_hook: Option<ForegroundEventHook>,
    volume_watcher: Option<VolumeWatcher>,
    privacy_watcher: Option<PrivacyWatcher>,
    network_watcher: Option<NetworkWatcher>,
    start_instant: Instant,
    last_frame: Instant,
    reduced_motion: bool,
    clock_timer_active: bool,
    contrast_timer_active: bool,
    contrast_fast_mode: bool,
    follow_cursor_timer_active: bool,
    shelf_expiry_deadline_secs: Option<i64>,
    tracking_mouse_leave: bool,
    leave_grace_active: bool,
    is_hidden: bool,
    is_yielding_fullscreen: bool,
    expanded_by_hover: bool,
    pre_drop_state: Option<IslandVisualState>,
    hovered_toolbar_idx: Option<usize>,
    active_monitor_device: String,
    active_monitor_rect: RectI32,
    window_rect_px: RectI32,
    last_effective_dpi: f32,
    last_region_shapes: Vec<RegionShapePx>,
    dpi: u32,
    toolbar_ids: Vec<String>,
    is_capturing: bool,
    screenshot_rev: u64,
    screenshot_thumb: Option<ThumbnailPreview>,
    screenshot_drag_file: Option<PathBuf>,
    gallery_thumbs: HashMap<u64, ThumbnailPreview>,
    pending_drag_start: Option<(i32, i32)>,
    pending_drag_file: Option<PathBuf>,
    pending_click_action: Option<PendingClickAction>,
    active_fly_in: Option<ActiveFlyIn>,
    pins: PinManager,
    countdown_remaining_s: Option<u8>,
    countdown_total_s: u8,
    // M4 providers & lazy settings
    media: MediaProvider,
    cover_rev: u64,
    cover_key: String,
    cover_thumb: Option<ThumbnailPreview>,
    shelf: ShelfStore,
    shelf_path: PathBuf,
    power: PowerProvider,
    volume: VolumeProvider,
    audio_devices: Vec<AudioOutputDevice>,
    privacy: PrivacyProvider,
    usb: UsbProvider,
    network: NetworkProvider,
    side_alerts: SideAlertsProvider,
    weather: WeatherProvider,
    agy: AgyMonitorProvider,
    settings_host: SettingsWindowHost,
    active_panel: ExpandedPanel,
    last_expanded_panel: ExpandedPanel,
    storage_pagers: StoragePanelPagers,
    spectrum_timer_active: bool,
    m4_poll_tick: u64,
    last_media_lyric_pair: (Option<String>, Option<String>),
}

impl IslandAppState {
    fn now_ms(&self) -> u64 {
        self.start_instant.elapsed().as_millis() as u64
    }

    fn effective_scale(&self) -> f64 {
        (self.dpi.max(48) as f64 / 96.0) * self.config.island_scale.factor()
    }

    fn effective_dpi(&self) -> f32 {
        ((self.dpi.max(48) as f64) * self.config.island_scale.factor()).max(48.0) as f32
    }

    fn save_config(&self) {
        if self.config_read_only {
            return;
        }
        if let Some(path) = &self.config_path {
            let _ = self.config.save_atomic(path);
        }
    }

    fn current_palette(&self) -> ThemePalette {
        match self.config.surface_theme {
            SurfaceThemeMode::Dark => ThemePalette::DARK,
            SurfaceThemeMode::Light => ThemePalette::LIGHT,
            SurfaceThemeMode::Auto => {
                if self.contrast.is_light_surface() {
                    ThemePalette::LIGHT
                } else {
                    ThemePalette::DARK
                }
            }
        }
    }

    fn compute_toolbar_ids(&self) -> Vec<String> {
        resolve_visible(
            &self.config.toolbar_order,
            &self.config.toolbar_hidden_items,
            |id| match id {
                "media" => self.config.media_enabled,
                "screenshot" => self.config.screenshot.enabled,
                "weather" => self.config.weather_enabled,
                "clock" => true,
                "power" => self.config.is_provider_enabled("power", true),
                "agy_quota" => self
                    .config
                    .is_provider_enabled("agy_quota", self.agy.has_local_install()),
                "shelf:clipboard" | "shelf:files" => self.config.shelf_enabled,
                _ => false,
            },
        )
    }

    fn toolbar_glyph(id: &str) -> &'static str {
        match id {
            "media" => "\u{E8D6}",
            "screenshot" => "\u{EB9F}",
            "weather" => "\u{E753}",
            "clock" => "\u{E823}",
            "power" => "\u{E83E}",
            "agy_quota" => "\u{E9D9}",
            "shelf:clipboard" => "\u{E8C8}",
            "shelf:files" => "\u{E8B7}",
            _ => "\u{E946}",
        }
    }

    /// Resolves the Pill's active ActivitySet honoring the user's sticky selected panel
    /// (so collapsing from Music/Weather/Screenshots/etc. stays on that module instead of
    /// reverting to Clock/Date), while allowing short-lived transient alerts to pop through.
    fn effective_pill_activities(&self) -> ActivitySet {
        let base = self.scheduler.peek_set().clone();
        if self.active_panel == ExpandedPanel::Auto {
            return base;
        }
        // Let active transient alerts / countdowns / fresh screenshot banners appear momentarily.
        if let Some(m) = base.main()
            && matches!(
                m.provider_id.as_str(),
                "notice" | "countdown" | "volume" | "usb" | "side_alerts" | "agy_alert" | "privacy"
            )
        {
            return base;
        }

        let lang = self.config.language;
        let pinned_resident = match self.active_panel {
            ExpandedPanel::Auto => return base,
            ExpandedPanel::Clock => self.clock.peek(),
            ExpandedPanel::Media => self
                .scheduler
                .current_of("media")
                .cloned()
                .or_else(|| self.clock.peek()),
            ExpandedPanel::Screenshots => {
                if self.shelf.screenshots.is_empty() {
                    self.clock.peek()
                } else {
                    let count = self.shelf.screenshots.len();
                    let mut act = IslandActivity::new(
                        "pin:screenshots",
                        "screenshot",
                        match lang {
                            UiLanguage::Zh => format!("截图 ({count})"),
                            UiLanguage::En => format!("Shots ({count})"),
                        },
                    );
                    act.glyph = "\u{EB9F}".into();
                    act.subtitle = self
                        .shelf
                        .screenshots
                        .first()
                        .map(|s| format!("{}×{}", s.width, s.height));
                    Some(act)
                }
            }
            ExpandedPanel::Weather => self.scheduler.current_of("weather").cloned().or_else(|| {
                let w = self.build_weather_render_view();
                if !w.enabled {
                    return self.clock.peek();
                }
                let mut act = IslandActivity::new(
                    "pin:weather",
                    "weather",
                    format!("{} {}", w.temp_text, w.condition),
                );
                act.glyph = "\u{E753}".into();
                if !w.location.is_empty() {
                    act.subtitle = Some(w.location);
                }
                Some(act)
            }),
            ExpandedPanel::Power => {
                let p = self.build_power_render_view();
                let title = if p.has_battery {
                    format!("{}%", p.percent)
                } else {
                    match lang {
                        UiLanguage::Zh => "AC 电源".into(),
                        UiLanguage::En => "AC Power".into(),
                    }
                };
                let mut act = IslandActivity::new("pin:power", "power", title);
                act.glyph = "\u{E83E}".into();
                act.subtitle = Some(p.status_line);
                Some(act)
            }
            ExpandedPanel::AgyQuota => {
                self.scheduler.current_of("agy_quota").cloned().or_else(|| {
                    let agy = self.build_agy_render_view();
                    let mut act = IslandActivity::new("pin:agy", "agy_quota", agy.title);
                    act.glyph = "\u{E9D9}".into();
                    if !agy.model_badge.is_empty() {
                        act.subtitle = Some(agy.model_badge);
                    } else if !agy.status_pill.is_empty() {
                        act.subtitle = Some(agy.status_pill);
                    }
                    Some(act)
                })
            }
            ExpandedPanel::ShelfClipboard => {
                if let Some(first) = self.shelf.clipboard.first() {
                    let count = self.shelf.clipboard.len();
                    let mut act = IslandActivity::new(
                        "pin:clipboard",
                        "clipboard",
                        match lang {
                            UiLanguage::Zh => format!("剪贴板 ({count})"),
                            UiLanguage::En => format!("Clipboard ({count})"),
                        },
                    );
                    act.glyph = "\u{E8C8}".into();
                    let short: String = first.preview.chars().take(18).collect();
                    act.subtitle = Some(short);
                    Some(act)
                } else {
                    self.clock.peek()
                }
            }
            ExpandedPanel::ShelfFiles => {
                if let Some(first) = self.shelf.files.first() {
                    let count = self.shelf.files.len();
                    let mut act = IslandActivity::new(
                        "pin:files",
                        "files",
                        match lang {
                            UiLanguage::Zh => format!("中转站 ({count})"),
                            UiLanguage::En => format!("File Shelf ({count})"),
                        },
                    );
                    act.glyph = "\u{E8B7}".into();
                    let short: String = first.display_name.chars().take(18).collect();
                    act.subtitle = Some(short);
                    Some(act)
                } else {
                    self.clock.peek()
                }
            }
        };

        ActivitySet {
            resident: pinned_resident.or(base.resident),
            transient: base.transient,
        }
    }

    fn compute_pill_target_width(&self) -> f64 {
        let effective = self.effective_pill_activities();
        let Some(main) = effective.main() else {
            return PILL_MIN_WIDTH;
        };
        let rolling_time = if main.provider_id == "clock" {
            self.clock.snapshot().map(|s| s.hm.as_str())
        } else {
            None
        };
        self.renderer.measure_pill_width(main, rolling_time)
    }

    fn is_currently_animating(&self) -> bool {
        self.animator.is_animating()
            || self.rolling_clock.is_animating()
            || self.active_fly_in.is_some()
    }

    fn sync_poll_timers(&mut self, out: &mut PendingActions) {
        let visible = !self.is_hidden && !self.is_yielding_fullscreen;
        let animating = self.is_currently_animating();

        if visible && !self.clock_timer_active {
            out.timers_to_set.push((TIMER_CLOCK, CLOCK_INTERVAL_MS));
            self.clock_timer_active = true;
        } else if !visible && self.clock_timer_active {
            out.timers_to_kill.push(TIMER_CLOCK);
            self.clock_timer_active = false;
        }

        let want_contrast =
            visible && !animating && self.config.surface_theme == SurfaceThemeMode::Auto;
        if let Some(bg) = &self.backdrop {
            bg.set_paused(!want_contrast);
        }
        if want_contrast && !self.contrast_timer_active {
            let interval = if self.contrast_fast_mode {
                CONTRAST_FAST_INTERVAL_MS
            } else {
                CONTRAST_INTERVAL_MS
            };
            out.timers_to_set.push((TIMER_CONTRAST, interval));
            self.contrast_timer_active = true;
        } else if !want_contrast && self.contrast_timer_active {
            out.timers_to_kill.push(TIMER_CONTRAST);
            self.contrast_timer_active = false;
        }

        let want_follow = visible && self.config.monitor_target == MonitorTargetMode::FollowCursor;
        if want_follow && !self.follow_cursor_timer_active {
            out.timers_to_set
                .push((TIMER_FOLLOW_CURSOR, FOLLOW_CURSOR_INTERVAL_MS));
            self.follow_cursor_timer_active = true;
        } else if !want_follow && self.follow_cursor_timer_active {
            out.timers_to_kill.push(TIMER_FOLLOW_CURSOR);
            self.follow_cursor_timer_active = false;
        }

        let want_spectrum =
            visible && self.config.pulse_enabled && self.media.is_playing_visible(&self.config);
        if want_spectrum && !self.spectrum_timer_active {
            out.timers_to_set
                .push((TIMER_SPECTRUM, SPECTRUM_INTERVAL_MS));
            self.spectrum_timer_active = true;
        } else if !want_spectrum && self.spectrum_timer_active {
            out.timers_to_kill.push(TIMER_SPECTRUM);
            self.spectrum_timer_active = false;
        }
    }

    fn sync_shelf_expiry_timer(&mut self, out: &mut PendingActions) {
        let next_deadline = if self.config.shelf_enabled {
            self.shelf.next_expiry_unix_secs(&self.config)
        } else {
            None
        };
        if next_deadline == self.shelf_expiry_deadline_secs {
            return;
        }
        self.shelf_expiry_deadline_secs = next_deadline;
        if let Some(deadline_secs) = next_deadline {
            let delta_secs = deadline_secs.saturating_sub(unix_now_secs()).max(1) as u64;
            let wait_ms = delta_secs
                .saturating_mul(1_000)
                .clamp(1_000, u64::from(MAX_SHELF_TIMER_MS)) as u32;
            out.timers_to_set.push((TIMER_SHELF_EXPIRY, wait_ms));
        } else {
            out.timers_to_kill.push(TIMER_SHELF_EXPIRY);
        }
    }

    fn stop_background_workers(&mut self) {
        let _ = self.backdrop.take();
        let _ = self.volume_watcher.take();
        let _ = self.privacy_watcher.take();
        let _ = self.network_watcher.take();
    }

    fn sync_expiry_timer(&self, out: &mut PendingActions) {
        let now_ms = self.now_ms();
        let next = match (
            self.scheduler.next_deadline_ms(),
            self.hotkeys.verification_deadline_ms(),
        ) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (Some(a), None) => Some(a),
            (None, Some(b)) => Some(b),
            (None, None) => None,
        };
        if let Some(deadline) = next {
            let wait_ms = deadline.saturating_sub(now_ms).clamp(16, 60_000) as u32;
            out.timers_to_set.push((TIMER_EXPIRY, wait_ms));
        } else {
            out.timers_to_kill.push(TIMER_EXPIRY);
        }
    }

    fn compute_region_shapes(&self) -> Vec<RegionShapePx> {
        let scale = self.effective_scale();
        if self.animator.is_animating() {
            // Keep a single generous bounding region while springs are in flight so Windows DWM
            // never suffers per-frame SetWindowRgn stalls or clips the expanding squircle against
            // the previous frame's region. Tight G3 squircle HRGN is re-applied once settled.
            let env = RectF64::from_xywh(
                0.0,
                0.0,
                WINDOW_WIDTH_BASE,
                self.animator.window_height_dip(),
            );
            return vec![RegionShapePx::Rect(scale_rect_px(env, scale, 0))];
        }

        let mut shapes = Vec::with_capacity(5);
        let body = self.animator.body_rect();

        if self.animator.visual_state() == IslandVisualState::Dot {
            let sensor = dot_sensor_rect(body);
            shapes.push(RegionShapePx::Rect(scale_rect_px(sensor, scale, 0)));
        } else {
            let r_px = (self.animator.corner_radius() * scale).round() as i32 + REGION_AA_PAD_PX;
            shapes.push(RegionShapePx::Squircle {
                rect: scale_rect_px(body, scale, REGION_AA_PAD_PX),
                radius_px: r_px.max(0),
            });
        }

        if let Some(split) = self.animator.split_circle_rect() {
            let r_px = (split.width() * 0.5 * scale).round() as i32 + REGION_AA_PAD_PX;
            shapes.push(RegionShapePx::Squircle {
                rect: scale_rect_px(split, scale, REGION_AA_PAD_PX),
                radius_px: r_px.max(0),
            });
        }
        if let Some(bridge) = self.animator.split_bridge_rect() {
            shapes.push(RegionShapePx::Rect(scale_rect_px(bridge, scale, 1)));
        }
        if let Some(tb) = self.animator.toolbar_layout(self.toolbar_ids.len()) {
            let s = self.animator.toolbar_scale.current().max(1.0);
            let cx = tb.shell_rect.center_x();
            let cy = tb.shell_rect.center_y();
            let half_w = tb.shell_rect.width() * 0.5 * s + 2.0;
            let half_h = tb.shell_rect.height() * 0.5 * s + 2.0;
            let padded = RectF64::from_xywh(cx - half_w, cy - half_h, half_w * 2.0, half_h * 2.0);
            let r_px = (dland_core::island_state::TOOLBAR_SHELL_RADIUS * s * scale).round() as i32
                + REGION_AA_PAD_PX;
            shapes.push(RegionShapePx::Squircle {
                rect: scale_rect_px(padded, scale, REGION_AA_PAD_PX),
                radius_px: r_px.max(0),
            });
        }
        if let Some(tb_bridge) = self.animator.toolbar_bridge_rect(self.toolbar_ids.len()) {
            shapes.push(RegionShapePx::Rect(scale_rect_px(tb_bridge, scale, 1)));
        }
        shapes
    }

    fn queue_region_if_changed(&mut self, out: &mut PendingActions) {
        let next = self.compute_region_shapes();
        if next != self.last_region_shapes {
            self.last_region_shapes = next.clone();
            out.region = Some(next);
        }
    }

    fn notify_visual_change(&mut self, out: &mut PendingActions) {
        self.mark_frame_start();
        if self.animator.is_toolbar_open() {
            self.toolbar_ids = self.compute_toolbar_ids();
        }
        let animating = self.is_currently_animating();
        self.sync_poll_timers(out);
        let required_h_px =
            (self.animator.window_height_dip() * self.effective_scale()).ceil() as i32;
        if !animating || required_h_px > self.window_rect_px.height {
            self.reposition_and_resize(out, false);
        }
        self.queue_region_if_changed(out);
        // When animating, let the waitable-swapchain main loop drive VSync-paced frames directly
        // instead of consuming a swapchain Present synchronously inside WndProc.
        if !animating && !self.is_hidden && !self.is_yielding_fullscreen {
            let _ = self.render_now();
        }
    }

    fn refresh_clock(&mut self, force_render: bool, out: &mut PendingActions) {
        let snap = sample_local_clock(self.config.language);
        let hm_changed = self.clock.snapshot().map(|s| s.hm.as_str()) != Some(snap.hm.as_str());
        let subtitle_changed =
            self.clock.snapshot().map(|s| s.subtitle.as_str()) != Some(snap.subtitle.as_str());
        let sec_changed = self.clock.snapshot().map(|s| s.second) != Some(snap.second);
        let expanded = self.animator.visual_state() == IslandVisualState::Expanded;

        self.rolling_clock.set_text(&snap.hm, self.reduced_motion);
        self.clock.set_snapshot(snap);
        if let Some(act) = self.clock.peek() {
            let _ = self.scheduler.upsert("clock", act, self.now_ms());
        }

        if (hm_changed || subtitle_changed)
            && self.animator.visual_state() == IslandVisualState::Pill
        {
            let target_w = self.compute_pill_target_width();
            self.animator.set_visual_state(
                IslandVisualState::Pill,
                target_w,
                false,
                self.reduced_motion,
            );
            self.notify_visual_change(out);
            return;
        }

        if (force_render || hm_changed || subtitle_changed || (expanded && sec_changed))
            && !self.is_hidden
            && !self.is_yielding_fullscreen
        {
            let _ = self.render_now();
        }
    }

    fn reposition_and_resize(&mut self, out: &mut PendingActions, force_monitor_check: bool) {
        let monitors = enumerate_monitors();
        let cursor = get_cursor_pos();
        let Some(monitor) = select_target_monitor(
            &monitors,
            self.config.monitor_target,
            self.config.target_monitor_device_name.as_deref(),
            cursor,
        ) else {
            return;
        };

        let target_h = self.animator.window_height_dip();
        let rect = calculate_island_window_rect(
            monitor,
            WINDOW_WIDTH_BASE,
            target_h,
            self.config.island_scale,
        );
        let monitor_changed = monitor.device_name != self.active_monitor_device;
        self.active_monitor_device = monitor.device_name.clone();
        self.active_monitor_rect = monitor.monitor_rect;
        self.dpi = monitor.dpi_x.max(48);
        let eff_dpi = self.effective_dpi();

        let rect_changed = rect != self.window_rect_px;
        let dpi_changed = (eff_dpi - self.last_effective_dpi).abs() > 0.01;
        if rect_changed || dpi_changed {
            self.window_rect_px = rect;
            self.last_effective_dpi = eff_dpi;
            out.move_pos = Some(rect);
            let resize_res = self
                .renderer
                .resize(rect.width as u32, rect.height as u32, eff_dpi);
            if matches!(resize_res, Err(RenderError::DeviceLost(_)))
                && let Ok(rebuilt) = DCompRenderer::new(
                    self.hwnd,
                    rect.width.max(1) as u32,
                    rect.height.max(1) as u32,
                    eff_dpi,
                )
            {
                self.renderer = rebuilt;
            }
            self.queue_region_if_changed(out);
            if !self.is_hidden && !self.is_yielding_fullscreen {
                // Always repaint immediately after ResizeBuffers so the island never flashes blank.
                let _ = self.render_now();
            }
        }

        if (monitor_changed || force_monitor_check) && !self.is_hidden {
            self.check_fullscreen(out);
        }
    }

    fn update_visibility(&mut self, out: &mut PendingActions) {
        let should_show = !self.is_hidden && !self.is_yielding_fullscreen;
        out.show_window = Some(should_show);
        if !should_show {
            self.media.set_loopback_active(false);
        }
        self.sync_poll_timers(out);
        if should_show {
            self.refresh_clock(false, out);
            self.queue_region_if_changed(out);
            let _ = self.render_now();
            self.mark_frame_start();
        }
    }

    fn mark_frame_start(&mut self) {
        self.last_frame = Instant::now();
    }

    fn wake_from_dot_if_needed(&mut self) {
        if self.config.dot_mode {
            self.config.dot_mode = false;
            self.save_config();
        }
    }

    fn render_now(&mut self) -> Result<(), RenderError> {
        let expanded = self.animator.visual_state() == IslandVisualState::Expanded;
        let expand_progress = self.animator.expand_progress();
        let resolved_panel = self.resolve_expanded_panel();
        if expanded {
            if resolved_panel != self.last_expanded_panel {
                self.storage_pagers.reset_all();
            }
            self.last_expanded_panel = resolved_panel;
        }
        // Keep rendering the outgoing expanded panel while collapsing (expand_progress > 0.16)
        // so d2d_draw crossfades it out cleanly instead of snapping away on frame 0.
        let panel_visible = expanded || expand_progress > 0.16;
        if !panel_visible {
            self.storage_pagers.reset_all();
        }
        let active_panel_for_draw = if expanded {
            resolved_panel
        } else {
            self.last_expanded_panel
        };

        let toolbar_selected = if self.active_panel != ExpandedPanel::Auto {
            self.active_panel
        } else {
            resolved_panel
        };
        let toolbar = self
            .animator
            .toolbar_layout(self.toolbar_ids.len())
            .map(|layout| ToolbarRenderState {
                shell_rect: layout.shell_rect,
                buttons: layout
                    .button_rects
                    .into_iter()
                    .enumerate()
                    .map(|(idx, rect)| {
                        let id = &self.toolbar_ids[idx];
                        let active = (expanded || self.active_panel != ExpandedPanel::Auto)
                            && match id.as_str() {
                                "clock" => toolbar_selected == ExpandedPanel::Clock,
                                "media" => toolbar_selected == ExpandedPanel::Media,
                                "screenshot" => toolbar_selected == ExpandedPanel::Screenshots,
                                "weather" => toolbar_selected == ExpandedPanel::Weather,
                                "power" => toolbar_selected == ExpandedPanel::Power,
                                "agy_quota" => toolbar_selected == ExpandedPanel::AgyQuota,
                                "shelf:clipboard" => {
                                    toolbar_selected == ExpandedPanel::ShelfClipboard
                                }
                                "shelf:files" => toolbar_selected == ExpandedPanel::ShelfFiles,
                                _ => false,
                            };
                        ToolbarButtonState {
                            rect,
                            glyph: Self::toolbar_glyph(id).to_string(),
                            hovered: self.hovered_toolbar_idx == Some(idx),
                            active,
                            disabled: false,
                        }
                    })
                    .collect(),
                scale: self.animator.toolbar_scale.current(),
                opacity: self.animator.toolbar_opacity.current(),
            });

        let expanded_clock = if panel_visible && active_panel_for_draw == ExpandedPanel::Clock {
            self.clock.snapshot().map(|s| ExpandedClockView {
                time_hms: s.hms.clone(),
                date_text: s.expanded_date.clone(),
                utc_offset: s.utc_offset.clone(),
                zone_name: s.zone_name.clone(),
            })
        } else {
            None
        };

        let effective_activities = self.effective_pill_activities();
        let main_is_screenshot = effective_activities
            .main()
            .is_some_and(|a| a.provider_id == "screenshot");
        let screenshot_thumbnail = if main_is_screenshot {
            self.screenshot_thumb.clone().or_else(|| {
                self.shelf
                    .screenshots
                    .first()
                    .and_then(|s| self.gallery_thumbs.get(&s.id).cloned())
            })
        } else {
            None
        };
        let screenshot_gallery_view =
            if panel_visible && active_panel_for_draw == ExpandedPanel::Screenshots {
                Some(self.build_screenshot_gallery_view())
            } else {
                None
            };

        let privacy_dots = if self.config.is_provider_enabled("privacy", true) {
            let priv_snap = self.privacy.snapshot();
            PrivacyDotsView {
                mic_active: priv_snap.mic_active,
                cam_active: priv_snap.cam_active,
            }
        } else {
            PrivacyDotsView {
                mic_active: false,
                cam_active: false,
            }
        };

        let show_expanded_media = panel_visible && active_panel_for_draw == ExpandedPanel::Media;
        let media_view = self.build_media_render_view(show_expanded_media);
        let shelf_view = if panel_visible {
            match active_panel_for_draw {
                ExpandedPanel::ShelfClipboard => Some(self.build_shelf_render_view(false)),
                ExpandedPanel::ShelfFiles => Some(self.build_shelf_render_view(true)),
                _ => None,
            }
        } else {
            None
        };
        let weather_view = if panel_visible && active_panel_for_draw == ExpandedPanel::Weather {
            Some(self.build_weather_render_view())
        } else {
            None
        };
        let power_view = if panel_visible && active_panel_for_draw == ExpandedPanel::Power {
            Some(self.build_power_render_view())
        } else {
            None
        };
        let agy_view = if panel_visible && active_panel_for_draw == ExpandedPanel::AgyQuota {
            Some(self.build_agy_render_view())
        } else {
            None
        };
        let drop_hover_label = match self.config.language {
            UiLanguage::Zh => "松手放入文件中转站".into(),
            UiLanguage::En => "Drop files into File Shelf".into(),
        };

        let frame = IslandFrameState {
            body_rect: self.animator.body_rect(),
            corner_radius: self.animator.corner_radius(),
            split_rect: self.animator.split_circle_rect(),
            split_scale: self.animator.split_scale.current(),
            toolbar,
            rolling_clock_chars: self.rolling_clock.chars().to_vec(),
            expanded_clock,
            screenshot_thumbnail,
            screenshot_gallery_view,
            privacy_dots,
            media_view,
            show_expanded_media,
            shelf_view,
            weather_view,
            power_view,
            agy_view,
            palette: self.current_palette(),
            activities: effective_activities,
            expanded,
            expand_progress,
            dot_mode: self.animator.visual_state() == IslandVisualState::Dot,
            content_opacity: self.animator.content_opacity.current(),
            absorption_pulse: self.animator.absorption_pulse,
            absorption_color: self.animator.absorption_color,
            drop_hover_glow: self.animator.drop_hover_glow.current(),
            drop_hover_label,
            morph_energy: self.animator.morph_velocity_energy(),
            dpi_scale: self.effective_scale(),
        };

        let res = self.renderer.render_frame(&frame);
        if matches!(res, Err(RenderError::DeviceLost(_))) {
            let eff_dpi = self.effective_dpi();
            if let Ok(rebuilt) = DCompRenderer::new(
                self.hwnd,
                self.window_rect_px.width.max(1) as u32,
                self.window_rect_px.height.max(1) as u32,
                eff_dpi,
            ) {
                self.renderer = rebuilt;
                return self.renderer.render_frame(&frame);
            }
        }
        res
    }

    fn resolve_expanded_panel(&self) -> ExpandedPanel {
        if self.active_panel != ExpandedPanel::Auto {
            return self.active_panel;
        }
        match self.scheduler.peek_main().map(|a| a.provider_id.as_str()) {
            Some("screenshot") if self.config.screenshot.enabled => ExpandedPanel::Screenshots,
            Some("media") if self.config.media_enabled => ExpandedPanel::Media,
            Some("weather") if self.config.weather_enabled => ExpandedPanel::Weather,
            Some("power") if self.config.is_provider_enabled("power", true) => ExpandedPanel::Power,
            Some("agy_quota" | "agy_alert")
                if self
                    .config
                    .is_provider_enabled("agy_quota", self.agy.has_local_install()) =>
            {
                ExpandedPanel::AgyQuota
            }
            _ => ExpandedPanel::Clock,
        }
    }

    fn active_storage_panel(&self) -> Option<StoragePanelKind> {
        match self.resolve_expanded_panel() {
            ExpandedPanel::ShelfClipboard => Some(StoragePanelKind::Clipboard),
            ExpandedPanel::ShelfFiles => Some(StoragePanelKind::Files),
            ExpandedPanel::Screenshots => Some(StoragePanelKind::Screenshots),
            _ => None,
        }
    }

    fn clamp_storage_pagers(&mut self) {
        self.storage_pagers
            .clipboard
            .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
        self.storage_pagers
            .files
            .clamp(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
        self.storage_pagers.screenshots.clamp(
            self.shelf.screenshots.len(),
            SCREENSHOT_GALLERY_VISIBLE_CARDS,
        );
    }

    fn current_output_is_headphone(&self) -> bool {
        if let Some(snap) = self.volume.snapshot()
            && !snap.device_name.is_empty()
        {
            return snap.is_headphone;
        }
        self.audio_devices
            .iter()
            .find(|d| d.is_default)
            .is_some_and(|d| d.is_headphone || is_headphone_device_name(&d.name))
    }

    fn current_output_device_name(&self) -> Option<String> {
        if let Some(snap) = self.volume.snapshot()
            && !snap.device_name.is_empty()
        {
            return Some(snap.device_name.clone());
        }
        self.audio_devices
            .iter()
            .find(|d| d.is_default)
            .map(|d| d.name.clone())
    }

    fn sync_scheduler_geometry(&mut self, wake_from_dot: bool) {
        let rm = self.reduced_motion;
        let is_split = self.scheduler.peek_set().is_split();
        self.animator.set_split_active(is_split, rm);

        let non_clock_main = self
            .scheduler
            .peek_main()
            .is_some_and(|m| m.provider_id != "clock");
        match self.animator.visual_state() {
            IslandVisualState::Dot if wake_from_dot && (non_clock_main || is_split) => {
                let target_w = self.compute_pill_target_width();
                self.animator
                    .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
            }
            IslandVisualState::Pill => {
                let target_w = self.compute_pill_target_width();
                self.animator
                    .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
            }
            _ => {}
        }
    }

    fn build_media_render_view(&self, force_when_empty: bool) -> Option<MediaRenderView> {
        if !self.config.media_enabled {
            return None;
        }
        let now_unix_ms = unix_now_ms();
        let out_dev = self.current_output_device_name();

        if let Some(snap) = self.media.latest()
            && !(self.config.ignore_browser_media && snap.is_browser_source())
            && (snap.playback != MediaPlaybackState::Stopped || force_when_empty)
        {
            let (lyric, lyric_sub) = if snap.playback == MediaPlaybackState::Playing {
                self.media.current_lyric_pair(&self.config, now_unix_ms)
            } else {
                (None, None)
            };
            let pos = snap.interpolated_position_ms(now_unix_ms);
            let accent_u32 = snap.cover.as_ref().map_or(0xFF38BDF8, |c| c.accent_argb);
            let accent = Rgba::rgb(
                ((accent_u32 >> 16) & 0xFF) as u8,
                ((accent_u32 >> 8) & 0xFF) as u8,
                (accent_u32 & 0xFF) as u8,
            );
            return Some(MediaRenderView {
                title: if snap.title.is_empty() {
                    match self.config.language {
                        UiLanguage::Zh => "暂无正在播放的媒体".into(),
                        UiLanguage::En => "Nothing playing".into(),
                    }
                } else {
                    snap.title.clone()
                },
                artist: snap.artist.clone(),
                lyric,
                lyric_sub,
                is_playing: snap.playback == MediaPlaybackState::Playing,
                progress: snap.progress_ratio(now_unix_ms).map(f64::from),
                position_label: format_mm_ss(pos),
                duration_label: format_mm_ss(snap.duration_ms),
                accent,
                spectrum_bars: self.media.spectrum_bars(),
                output_device_name: out_dev,
                cover: self.cover_thumb.clone(),
            });
        }

        if force_when_empty {
            return Some(MediaRenderView {
                title: match self.config.language {
                    UiLanguage::Zh => "暂无正在播放的媒体".into(),
                    UiLanguage::En => "No active media session".into(),
                },
                artist: match self.config.language {
                    UiLanguage::Zh => "开始播放音乐后将自动显示封面、歌词与频谱".into(),
                    UiLanguage::En => "Play audio to see cover art, lyrics, and spectrum".into(),
                },
                lyric: None,
                lyric_sub: None,
                is_playing: false,
                progress: None,
                position_label: "00:00".into(),
                duration_label: "00:00".into(),
                accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                spectrum_bars: [0.0; 8],
                output_device_name: out_dev,
                cover: None,
            });
        }
        None
    }

    fn build_screenshot_gallery_view(&self) -> ScreenshotGalleryView {
        let lang = self.config.language;
        let total = self.shelf.screenshots.len();
        let range = self
            .storage_pagers
            .screenshots
            .visible_range(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let page_index = self
            .storage_pagers
            .screenshots
            .current_page(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let page_count = StoragePager::page_count(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let items = self.shelf.screenshots[range]
            .iter()
            .map(|s| ScreenshotGalleryItem {
                id: s.id,
                size_label: format!("{}×{}", s.width, s.height),
                file_name: s.display_name.clone(),
                pinned: s.pinned,
                thumb: self.gallery_thumbs.get(&s.id).cloned(),
            })
            .collect();
        ScreenshotGalleryView {
            title: match lang {
                UiLanguage::Zh => format!("截图库 ({total})"),
                UiLanguage::En => format!("Screenshots ({total})"),
            },
            empty_hint: match lang {
                UiLanguage::Zh => "使用快捷键截图后将自动收纳于此（点击复制 · 拖拽分享）".into(),
                UiLanguage::En => {
                    "Captured screenshots appear here (click to copy · drag out)".into()
                }
            },
            clear_label: match lang {
                UiLanguage::Zh => "清空".into(),
                UiLanguage::En => "Clear".into(),
            },
            page_index,
            page_count,
            items,
        }
    }

    /// Lazily decodes thumbnails from disk for persisted screenshots on the visible gallery page.
    fn ensure_gallery_thumbs_loaded(&mut self) {
        let total = self.shelf.screenshots.len();
        let range = self
            .storage_pagers
            .screenshots
            .visible_range(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let missing: Vec<(u64, String)> = self.shelf.screenshots[range]
            .iter()
            .filter(|s| !self.gallery_thumbs.contains_key(&s.id))
            .map(|s| (s.id, s.path.clone()))
            .collect();
        for (id, path) in missing {
            let Ok(bytes) = std::fs::read(&path) else {
                continue;
            };
            let Ok((w, h, bgra)) = decode_image_wic(&bytes) else {
                continue;
            };
            let (tw, th, tbgra) = downscale_bgra_box(&bgra, w, h, 160, 100);
            if tw > 0 && th > 0 {
                self.screenshot_rev = self.screenshot_rev.saturating_add(1);
                self.gallery_thumbs.insert(
                    id,
                    ThumbnailPreview {
                        revision: self.screenshot_rev,
                        width: tw,
                        height: th,
                        bgra: Arc::from(tbgra),
                    },
                );
            }
        }
    }

    /// Launches a GPU-accelerated S-curve fly-in animation from `start_rect_px` into the Dynamic Island.
    fn start_fly_in(
        &mut self,
        kind: FlyInKind,
        start_rect_px: RectI32,
        thumb: Option<&ThumbnailPreview>,
    ) {
        if self.is_hidden || self.is_yielding_fullscreen || self.is_capturing {
            return;
        }
        // Drop any previous active fly-in cleanly first.
        self.active_fly_in = None;

        let monitors = enumerate_monitors();
        let Some(monitor) = monitors
            .iter()
            .find(|m| m.device_name == self.active_monitor_device)
            .or_else(|| monitors.iter().find(|m| m.is_primary))
            .or_else(|| monitors.first())
        else {
            return;
        };

        let mon_rect = monitor.monitor_rect;
        if mon_rect.width <= 0 || mon_rect.height <= 0 {
            return;
        }
        let mon_dpi = monitor.dpi_x.max(48) as f32;
        let mon_scale = (mon_dpi as f64) / 96.0;
        let mon_w_dip = mon_rect.width as f64 / mon_scale;
        let mon_h_dip = mon_rect.height as f64 / mon_scale;

        let start_dip = RectF64::from_xywh(
            (start_rect_px.x - mon_rect.x) as f64 / mon_scale,
            (start_rect_px.y - mon_rect.y) as f64 / mon_scale,
            (start_rect_px.width.max(32)) as f64 / mon_scale,
            (start_rect_px.height.max(24)) as f64 / mon_scale,
        );

        let eff_scale = self.effective_scale();
        let body = self.animator.body_rect();
        let island_entry_px_x = self.window_rect_px.x as f64 + body.center_x() * eff_scale;
        let island_entry_px_y = self.window_rect_px.y as f64 + (body.bottom - 4.0) * eff_scale;
        let target_dip = PointF64::new(
            (island_entry_px_x - mon_rect.x as f64) / mon_scale,
            (island_entry_px_y - mon_rect.y as f64) / mon_scale,
        );

        let Ok(hinst) = (unsafe { GetModuleHandleW(None) }) else {
            return;
        };
        let Ok(overlay_hwnd) = (unsafe {
            CreateWindowExW(
                WS_EX_NOREDIRECTIONBITMAP
                    | WS_EX_TOPMOST
                    | WS_EX_TOOLWINDOW
                    | WS_EX_NOACTIVATE
                    | WS_EX_TRANSPARENT,
                w!("DLAND_FLYIN_WND"),
                w!("DLAND_FLYIN"),
                WS_POPUP,
                mon_rect.x,
                mon_rect.y,
                mon_rect.width,
                mon_rect.height,
                None,
                None,
                Some(hinst.into()),
                None,
            )
        }) else {
            return;
        };

        let Ok(surface) = self.renderer.create_fly_in_surface(
            overlay_hwnd,
            mon_rect.width as u32,
            mon_rect.height as u32,
            mon_dpi,
            thumb,
        ) else {
            unsafe {
                let _ = DestroyWindow(overlay_hwnd);
            }
            return;
        };

        let anim = FlyInAnimation::new(
            kind,
            start_dip,
            target_dip,
            mon_w_dip,
            mon_h_dip,
            self.reduced_motion,
        );
        let init_frame = anim.sample();
        let palette = self.current_palette();
        let _ = surface.render(&init_frame, &anim.kind, &palette, &self.renderer.formats);
        unsafe {
            let _ = ShowWindow(overlay_hwnd, SW_SHOWNOACTIVATE);
            // Keep the Dynamic Island window layered directly above the fly-in overlay
            // so the flying card visibly dives UNDER/INTO the island's bottom edge!
            let _ = SetWindowPos(
                self.hwnd,
                Some(HWND_TOPMOST),
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE,
            );
        }

        self.active_fly_in = Some(ActiveFlyIn {
            hwnd: overlay_hwnd,
            surface: Some(surface),
            anim,
        });
        self.mark_frame_start();
    }

    fn build_shelf_render_view(&self, is_files: bool) -> ShelfRenderView {
        let lang = self.config.language;
        let clear_label = match lang {
            UiLanguage::Zh => "清空".into(),
            UiLanguage::En => "Clear".into(),
        };
        if is_files {
            let total = self.shelf.files.len();
            let range = self
                .storage_pagers
                .files
                .visible_range(total, SHELF_VISIBLE_ROWS);
            let page_index = self
                .storage_pagers
                .files
                .current_page(total, SHELF_VISIBLE_ROWS);
            let page_count = StoragePager::page_count(total, SHELF_VISIBLE_ROWS);
            let items = self.shelf.files[range]
                .iter()
                .map(|f| ShelfRenderItem {
                    id: f.id,
                    label: f.display_name.clone(),
                    meta: f.path.clone(),
                    pinned: f.pinned,
                    is_dir: f.is_dir,
                })
                .collect();
            ShelfRenderView {
                is_files: true,
                title: match lang {
                    UiLanguage::Zh => format!("文件中转站 ({total})"),
                    UiLanguage::En => format!("File Shelf ({total})"),
                },
                empty_hint: match lang {
                    UiLanguage::Zh => {
                        "将文件或文件夹拖入灵动岛即可收纳（点击打开 · 拖拽传出）".into()
                    }
                    UiLanguage::En => {
                        "Drag & drop files onto the island to stash (click to open · drag out)"
                            .into()
                    }
                },
                clear_label,
                page_index,
                page_count,
                items,
            }
        } else {
            let total = self.shelf.clipboard.len();
            let range = self
                .storage_pagers
                .clipboard
                .visible_range(total, SHELF_VISIBLE_ROWS);
            let page_index = self
                .storage_pagers
                .clipboard
                .current_page(total, SHELF_VISIBLE_ROWS);
            let page_count = StoragePager::page_count(total, SHELF_VISIBLE_ROWS);
            let items = self.shelf.clipboard[range]
                .iter()
                .map(|c| ShelfRenderItem {
                    id: c.id,
                    label: c.preview.clone(),
                    meta: String::new(),
                    pinned: c.pinned,
                    is_dir: false,
                })
                .collect();
            ShelfRenderView {
                is_files: false,
                title: match lang {
                    UiLanguage::Zh => format!("剪贴板历史 ({total})"),
                    UiLanguage::En => format!("Clipboard History ({total})"),
                },
                empty_hint: match lang {
                    UiLanguage::Zh => "复制文本后自动记录，点击条目一键恢复".into(),
                    UiLanguage::En => "Copied text appears here; click to restore".into(),
                },
                clear_label,
                page_index,
                page_count,
                items,
            }
        }
    }

    fn build_weather_render_view(&self) -> WeatherRenderView {
        let lang = self.config.language;
        if !self.config.weather_enabled {
            return WeatherRenderView {
                temp_text: "--°".into(),
                condition: match lang {
                    UiLanguage::Zh => "在线天气已关闭".into(),
                    UiLanguage::En => "Online weather is disabled".into(),
                },
                location: String::new(),
                summary: match lang {
                    UiLanguage::Zh => "可在设置中心开启 Open-Meteo 实时天气与降水预报".into(),
                    UiLanguage::En => {
                        "Enable Open-Meteo weather in Settings to fetch forecasts".into()
                    }
                },
                bars: Vec::new(),
                highlight_from: -1,
                highlight_to: -1,
                enabled: false,
            };
        }
        if let Some(snap) = self.weather.latest() {
            let (hi_from, hi_to) = dland_core::weather::highlight_range(&snap.outlook);
            let age_secs = unix_now_secs().saturating_sub(snap.updated_unix_secs);
            let age_tag = if age_secs < 60 {
                match lang {
                    UiLanguage::Zh => "刚刚".to_string(),
                    UiLanguage::En => "Just now".to_string(),
                }
            } else {
                let mins = (age_secs / 60).max(1);
                match lang {
                    UiLanguage::Zh => format!("{mins}分钟前"),
                    UiLanguage::En => format!("{mins}m ago"),
                }
            };
            return WeatherRenderView {
                temp_text: format!("{}°", snap.temperature_c.round() as i32),
                condition: snap.condition(lang).to_string(),
                location: snap.location_label.clone(),
                summary: snap.summary_line_with_time(lang, Some(&age_tag)),
                bars: snap.outlook.bars.clone(),
                highlight_from: hi_from,
                highlight_to: hi_to,
                enabled: true,
            };
        }
        let has_err = self.weather.last_error().is_some();
        WeatherRenderView {
            temp_text: "--°".into(),
            condition: if has_err {
                match lang {
                    UiLanguage::Zh => "天气获取失败".into(),
                    UiLanguage::En => "Weather fetch failed".into(),
                }
            } else {
                match lang {
                    UiLanguage::Zh => "正在获取天气…".into(),
                    UiLanguage::En => "Fetching weather…".into(),
                }
            },
            location: self
                .config
                .weather_region
                .clone()
                .unwrap_or_else(|| match lang {
                    UiLanguage::Zh => "自动定位".into(),
                    UiLanguage::En => "Auto".into(),
                }),
            summary: self
                .weather
                .last_error()
                .map(ToString::to_string)
                .unwrap_or_else(|| match lang {
                    UiLanguage::Zh => "Open-Meteo 实时天气请求中".into(),
                    UiLanguage::En => "Contacting Open-Meteo".into(),
                }),
            bars: Vec::new(),
            highlight_from: -1,
            highlight_to: -1,
            enabled: true,
        }
    }

    fn build_power_render_view(&self) -> PowerRenderView {
        let lang = self.config.language;
        if let Some(snap) = self.power.snapshot() {
            let status_line = if !snap.has_battery {
                match lang {
                    UiLanguage::Zh => "台式机电源供电".into(),
                    UiLanguage::En => "Desktop AC Power".into(),
                }
            } else if snap.energy_saver {
                match lang {
                    UiLanguage::Zh => "Win11 节能模式已开启".into(),
                    UiLanguage::En => "Energy Saver Active".into(),
                }
            } else if snap.on_ac {
                match lang {
                    UiLanguage::Zh => "正在充电".into(),
                    UiLanguage::En => "Charging on AC".into(),
                }
            } else {
                match lang {
                    UiLanguage::Zh => "正在使用电池".into(),
                    UiLanguage::En => "On Battery".into(),
                }
            };
            let detail_line = snap.summary_subtitle(lang).unwrap_or_else(|| match lang {
                UiLanguage::Zh => "电源状态正常".into(),
                UiLanguage::En => "Power nominal".into(),
            });
            PowerRenderView {
                percent: snap.percent,
                has_battery: snap.has_battery,
                ac_online: snap.on_ac,
                energy_saver: snap.energy_saver,
                status_line,
                detail_line,
            }
        } else {
            PowerRenderView {
                percent: 100,
                has_battery: false,
                ac_online: true,
                energy_saver: false,
                status_line: match lang {
                    UiLanguage::Zh => "电源状态检测中".into(),
                    UiLanguage::En => "Checking power status".into(),
                },
                detail_line: String::new(),
            }
        }
    }

    fn build_agy_render_view(&self) -> AgyRenderView {
        let lang = self.config.language;
        let now_ms = unix_now_ms();
        let snap = self.agy.snapshot();
        let is_light = self.current_palette().is_light;

        let tone_rgba = |tone: AgyQuotaTone| match tone {
            AgyQuotaTone::Ok => Rgba::rgb(0x07, 0xC1, 0x60),
            AgyQuotaTone::Warning if is_light => Rgba::rgb(0xD9, 0x77, 0x06),
            AgyQuotaTone::Warning => Rgba::rgb(0xFF, 0xD6, 0x0A),
            AgyQuotaTone::Critical => Rgba::rgb(0xFF, 0x45, 0x3A),
            AgyQuotaTone::Unknown => Rgba::rgb(0x8E, 0x8E, 0x93),
        };
        let ctx_tone_rgba = |tone: AgyContextTone| match tone {
            AgyContextTone::Critical => Rgba::rgb(0xFF, 0x45, 0x3A),
            AgyContextTone::Warning if is_light => Rgba::rgb(0xD9, 0x77, 0x06),
            AgyContextTone::Warning => Rgba::rgb(0xFF, 0xD6, 0x0A),
            AgyContextTone::Normal if is_light => Rgba::rgb(0x02, 0x84, 0xC7),
            AgyContextTone::Normal => Rgba::rgb(0x38, 0xBD, 0xF8),
            AgyContextTone::Unknown => Rgba::rgb(0x8E, 0x8E, 0x93),
        };
        let category_rgba = |kind: AgyContextCategoryKind| match kind {
            AgyContextCategoryKind::ChatMessages => Rgba::rgb(0x38, 0xBD, 0xF8),
            AgyContextCategoryKind::SystemPrompt => Rgba::rgb(0xA7, 0x8B, 0xFA),
            AgyContextCategoryKind::Tools | AgyContextCategoryKind::McpTools => {
                Rgba::rgb(0x2D, 0xD4, 0xBF)
            }
            AgyContextCategoryKind::Skills | AgyContextCategoryKind::Rules => {
                Rgba::rgb(0xFB, 0xBF, 0x24)
            }
            AgyContextCategoryKind::Subagents | AgyContextCategoryKind::Plugins => {
                Rgba::rgb(0xF4, 0x72, 0xB6)
            }
            AgyContextCategoryKind::OtherInstructions | AgyContextCategoryKind::Other => {
                Rgba::rgb(0x94, 0xA3, 0xB8)
            }
        };

        let active_acc = snap.active_account();
        let title = active_acc
            .map(|a| {
                let name = a.alias.as_deref().unwrap_or(a.label.as_str());
                if snap.accounts.len() > 1 {
                    format!("AGY · {name} (+{})", snap.accounts.len() - 1)
                } else {
                    format!("AGY · {name}")
                }
            })
            .unwrap_or_else(|| "Antigravity (AGY)".into());

        let model_badge = snap
            .active_model_name
            .as_deref()
            .map(shorten_model_name)
            .unwrap_or_default();

        let status_pill = if let Some(cl) = snap.checklist.filter(|c| c.has_valid_progress()) {
            format!("{}/{} · {}%", cl.done, cl.total, cl.strict_percent())
        } else if snap.is_running {
            match lang {
                UiLanguage::Zh => "运行中".into(),
                UiLanguage::En => "Running".into(),
            }
        } else if snap.overall_tone == AgyQuotaTone::Critical {
            match lang {
                UiLanguage::Zh => "低配额".into(),
                UiLanguage::En => "Low Quota".into(),
            }
        } else if snap.overall_tone == AgyQuotaTone::Warning {
            match lang {
                UiLanguage::Zh => "注意配额".into(),
                UiLanguage::En => "Watch".into(),
            }
        } else {
            String::new()
        };

        let pools: Vec<AgyPoolRenderRow> = active_acc
            .map(|acc| {
                acc.pools
                    .iter()
                    .take(3)
                    .map(|p| {
                        let (pct_5h, reset_5h, tone_5h) = match &p.window_5h {
                            Some(w) => (
                                Some((w.effective_fraction.clamp(0.0, 1.0) * 100.0).round() as u8),
                                format_reset_countdown(w.reset_time_ms, w.is_reset, now_ms, lang),
                                tone_rgba(w.tone),
                            ),
                            None => (None, String::new(), Rgba::rgb(0x8E, 0x8E, 0x93)),
                        };
                        let (pct_weekly, reset_weekly, tone_weekly) = match &p.window_weekly {
                            Some(w) => (
                                Some((w.effective_fraction.clamp(0.0, 1.0) * 100.0).round() as u8),
                                format_reset_countdown(w.reset_time_ms, w.is_reset, now_ms, lang),
                                tone_rgba(w.tone),
                            ),
                            None => (None, String::new(), Rgba::rgb(0x8E, 0x8E, 0x93)),
                        };
                        AgyPoolRenderRow {
                            name: p.short_name.clone(),
                            pct_5h,
                            reset_5h,
                            tone_5h,
                            pct_weekly,
                            reset_weekly,
                            tone_weekly,
                        }
                    })
                    .collect()
            })
            .unwrap_or_default();

        let (context_label, context_fraction, context_tone_color, context_slices) =
            if let Some(ctx) = snap.context_window.as_ref().filter(|c| c.is_valid()) {
                let frac = ctx.usage_fraction();
                let pct = (frac * 100.0).round() as i32;
                let mut label = format!(
                    "{} / {} ({pct}%)",
                    format_tokens(ctx.used_tokens),
                    format_tokens(ctx.max_context_tokens)
                );
                if let Some(saved) = ctx.last_compacted_saved_tokens.filter(|&s| s > 0) {
                    let tag = match lang {
                        UiLanguage::Zh => format!(" · 压缩 -{}", format_tokens(saved)),
                        UiLanguage::En => format!(" · Compacted -{}", format_tokens(saved)),
                    };
                    label.push_str(&tag);
                } else if let Some(eta_s) = ctx.estimated_time_to_full_secs {
                    let eta_m = (eta_s / 60).max(1);
                    label.push_str(&format!(" · ~{eta_m}m"));
                }
                let positive_cats: Vec<_> =
                    ctx.categories.iter().filter(|c| c.tokens > 0).collect();
                let token_counts: Vec<i64> = positive_cats.iter().map(|c| c.tokens).collect();
                let fractions = compute_agy_context_slice_fractions(&token_counts);
                let slices = positive_cats
                    .into_iter()
                    .zip(fractions)
                    .map(|(c, fraction)| AgyContextSliceRender {
                        fraction,
                        color: category_rgba(c.kind),
                    })
                    .collect();
                (
                    label,
                    Some(frac.clamp(0.0, 1.0) as f32),
                    ctx_tone_rgba(ctx.tone()),
                    slices,
                )
            } else {
                (String::new(), None, Rgba::rgb(0x38, 0xBD, 0xF8), Vec::new())
            };

        let has_data = !pools.is_empty() || context_fraction.is_some();
        let empty_hint = if !snap.has_local_install {
            match lang {
                UiLanguage::Zh => {
                    "未检测到本地 Antigravity 目录 (~/.gemini/antigravity)；完全本地只读监测".into()
                }
                UiLanguage::En => {
                    "Antigravity not detected (~/.gemini/antigravity); local read-only monitor"
                        .into()
                }
            }
        } else {
            match lang {
                UiLanguage::Zh => "暂未发现本地配额或会话数据，运行 Antigravity 后自动同步".into(),
                UiLanguage::En => {
                    "No local quota or conversation data yet; updates automatically".into()
                }
            }
        };

        AgyRenderView {
            title,
            model_badge,
            status_pill,
            is_running: snap.is_running,
            has_data,
            empty_hint,
            pools,
            context_label,
            context_fraction,
            context_tone_color,
            context_slices,
        }
    }

    fn show_transient_notice(
        &mut self,
        id: &str,
        glyph: &str,
        title: &str,
        out: &mut PendingActions,
    ) {
        let now_ms = self.now_ms();
        self.show_transient_notice_for(id, glyph, title, 2_200, now_ms, out);
    }

    fn show_transient_notice_for(
        &mut self,
        id: &str,
        glyph: &str,
        title: &str,
        duration_ms: u64,
        now_ms: u64,
        out: &mut PendingActions,
    ) {
        let mut act = IslandActivity::new(id, "notice", title);
        act.priority = ActivityPriority::High;
        act.glyph = glyph.to_string();
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(duration_ms);
        if self.scheduler.upsert("notice", act, now_ms).is_some() {
            if matches!(
                self.animator.visual_state(),
                IslandVisualState::Dot | IslandVisualState::Pill
            ) {
                let target_w = self.compute_pill_target_width();
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            self.sync_expiry_timer(out);
            self.notify_visual_change(out);
        }
    }

    /// Starts the live 6-second hotkey anti-hijack verification flow and arms `TIMER_EXPIRY`.
    fn begin_hotkey_verification(
        &mut self,
        kind: HotkeyKind,
        candidate: HotkeyBinding,
        out: &mut PendingActions,
    ) {
        if self.is_hidden {
            self.is_hidden = false;
            self.update_visibility(out);
        }
        let now_ms = self.now_ms();
        let label = candidate.label.clone();
        if self
            .hotkeys
            .begin_verification(self.hwnd, kind, candidate, now_ms)
        {
            let msg = match self.config.language {
                UiLanguage::Zh => format!("6秒内按 {label} 验证"),
                UiLanguage::En => format!("Press {label} in 6s to verify"),
            };
            self.show_transient_notice_for(
                "hk:verify",
                "\u{E765}",
                &msg,
                HOTKEY_VERIFY_TIMEOUT_MS,
                now_ms,
                out,
            );
        } else {
            let msg = match self.config.language {
                UiLanguage::Zh => format!("快捷键 {label} 已被占用"),
                UiLanguage::En => format!("Hotkey {label} is in use"),
            };
            self.show_transient_notice_for("hk:conflict", "\u{E7BA}", &msg, 2_600, now_ms, out);
        }
        self.sync_expiry_timer(out);
    }

    fn handle_hotkey(&mut self, kind: HotkeyKind, out: &mut PendingActions) {
        match kind {
            HotkeyKind::Expand => {
                let next = match self.animator.visual_state() {
                    IslandVisualState::Expanded => IslandVisualState::Pill,
                    _ => IslandVisualState::Expanded,
                };
                self.is_hidden = false;
                self.expanded_by_hover = false;
                self.wake_from_dot_if_needed();
                if next == IslandVisualState::Expanded
                    && self.resolve_expanded_panel() == ExpandedPanel::Screenshots
                {
                    self.ensure_gallery_thumbs_loaded();
                }
                let target_w = if next == IslandVisualState::Expanded {
                    EXPANDED_DEFAULT_WIDTH_DIP
                } else {
                    self.compute_pill_target_width()
                };
                self.animator
                    .set_visual_state(next, target_w, false, self.reduced_motion);
                self.update_visibility(out);
                self.notify_visual_change(out);
            }
            HotkeyKind::Dot => {
                self.config.dot_mode = !self.config.dot_mode;
                self.save_config();
                self.expanded_by_hover = false;
                let next = if self.config.dot_mode {
                    IslandVisualState::Dot
                } else {
                    IslandVisualState::Pill
                };
                let target_w = self.compute_pill_target_width();
                self.animator
                    .set_visual_state(next, target_w, false, self.reduced_motion);
                self.notify_visual_change(out);
            }
            HotkeyKind::Hide => {
                self.is_hidden = !self.is_hidden;
                self.update_visibility(out);
            }
            HotkeyKind::Screenshot => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(out);
                } else if !self.is_capturing {
                    if self.countdown_remaining_s.is_some() {
                        self.cancel_countdown(false, out);
                    }
                    out.launch_screenshot = true;
                }
            }
            HotkeyKind::ScreenshotRepeatLast => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(out);
                } else if let Some(last_region) = self.config.screenshot.last_region {
                    if !self.is_capturing {
                        if self.countdown_remaining_s.is_some() {
                            self.cancel_countdown(false, out);
                        }
                        out.launch_repeat_screenshot = Some(last_region);
                    }
                } else {
                    if self.is_hidden {
                        self.is_hidden = false;
                        self.update_visibility(out);
                    }
                    let msg = match self.config.language {
                        UiLanguage::Zh => "尚无上次截图区域",
                        UiLanguage::En => "No previous screenshot region",
                    };
                    self.show_transient_notice("shot:repeat:none", "\u{F406}", msg, out);
                }
            }
            HotkeyKind::ScreenshotDelayed => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(out);
                } else if self.countdown_remaining_s.is_some() {
                    self.cancel_countdown(true, out);
                } else if !self.is_capturing {
                    let secs = self.config.screenshot.delayed_seconds.clamp(1, 15);
                    self.countdown_total_s = secs;
                    self.countdown_remaining_s = Some(secs);
                    out.timers_to_set.push((TIMER_SHOT_COUNTDOWN, 1_000));
                    self.update_countdown_activity(secs, out);
                }
            }
            HotkeyKind::ScreenshotPinClipboard => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(out);
                } else if !self.is_capturing {
                    if self.countdown_remaining_s.is_some() {
                        self.cancel_countdown(false, out);
                    }
                    out.pin_clipboard = true;
                }
            }
            HotkeyKind::Settings => {
                out.open_settings = true;
            }
            HotkeyKind::Clipboard => {
                self.open_or_toggle_panel(ExpandedPanel::ShelfClipboard, out);
            }
            HotkeyKind::Files => {
                self.open_or_toggle_panel(ExpandedPanel::ShelfFiles, out);
            }
        }
    }

    fn show_screenshot_disabled_notice(&mut self, out: &mut PendingActions) {
        if self.is_hidden {
            self.is_hidden = false;
            self.update_visibility(out);
        }
        let msg = match self.config.language {
            UiLanguage::Zh => "截图功能已在配置中禁用",
            UiLanguage::En => "Screenshot is disabled in config",
        };
        self.show_transient_notice("shot:disabled", "\u{E7BA}", msg, out);
    }

    fn update_countdown_activity(&mut self, remaining_s: u8, out: &mut PendingActions) {
        if self.is_hidden {
            self.is_hidden = false;
            self.update_visibility(out);
        }
        let title = match self.config.language {
            UiLanguage::Zh => format!("{remaining_s}s 后截图"),
            UiLanguage::En => format!("Capture in {remaining_s}s"),
        };
        let sub = match self.config.language {
            UiLanguage::Zh => "再按快捷键可取消",
            UiLanguage::En => "Press again to cancel",
        };
        let total = self.countdown_total_s.max(1) as f64;
        let done = (total - remaining_s as f64).clamp(0.0, total);
        let mut act = IslandActivity::new("shot:countdown", "countdown", title);
        act.priority = ActivityPriority::High;
        act.glyph = "\u{E916}".to_string();
        act.subtitle = Some(sub.to_string());
        act.progress = Some((done / total).clamp(0.0, 1.0));
        act.wants_main_slot = true;

        let now_ms = self.now_ms();
        if self.scheduler.upsert("countdown", act, now_ms).is_some() {
            if matches!(
                self.animator.visual_state(),
                IslandVisualState::Dot | IslandVisualState::Pill
            ) {
                let target_w = self.compute_pill_target_width();
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            self.notify_visual_change(out);
        }
    }

    fn cancel_countdown(&mut self, notify: bool, out: &mut PendingActions) {
        self.countdown_remaining_s = None;
        out.timers_to_kill.push(TIMER_SHOT_COUNTDOWN);
        let now_ms = self.now_ms();
        let _ = self.scheduler.clear("countdown", now_ms);
        if notify {
            let msg = match self.config.language {
                UiLanguage::Zh => "已取消延时截图",
                UiLanguage::En => "Delayed screenshot cancelled",
            };
            self.show_transient_notice("shot:countdown:cancel", "\u{E711}", msg, out);
        } else {
            if self.config.dot_mode
                && !self.scheduler.peek_set().is_split()
                && self
                    .scheduler
                    .peek_main()
                    .is_some_and(|m| m.provider_id == "clock")
                && self.animator.visual_state() == IslandVisualState::Pill
            {
                self.animator.set_visual_state(
                    IslandVisualState::Dot,
                    DOT_WIDTH,
                    false,
                    self.reduced_motion,
                );
            } else if self.animator.visual_state() == IslandVisualState::Pill {
                let target_w = self.compute_pill_target_width();
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            self.notify_visual_change(out);
        }
    }

    fn present_screenshot_capsule(
        &mut self,
        res: CaptureResult,
        pinned: bool,
        pin_failed: bool,
        out: &mut PendingActions,
    ) {
        let selection_px = res.selection_px;
        self.config.screenshot.last_region = Some(selection_px);
        if !res.updated_tool_styles.is_empty() {
            self.config.screenshot.tool_styles = res.updated_tool_styles;
        }
        self.save_config();

        self.screenshot_rev = self.screenshot_rev.saturating_add(1);
        self.screenshot_thumb = if res.thumbnail_w > 0 && res.thumbnail_h > 0 {
            Some(ThumbnailPreview {
                revision: self.screenshot_rev,
                width: res.thumbnail_w,
                height: res.thumbnail_h,
                bgra: Arc::from(res.thumbnail_bgra),
            })
        } else {
            None
        };

        // Ensure every completed screenshot has a persistent file for the Screenshot Gallery
        // (even copy-only screenshots), so clicking the toolbar Screenshots icon always finds them.
        let gallery_path: Option<PathBuf> = if let Some(saved) = res.saved_path.clone() {
            Some(saved)
        } else if !res.png_bytes.is_empty() {
            let dir = clipboard::win32::default_screenshots_dir();
            let _ = std::fs::create_dir_all(&dir);
            let file_path = dir.join(format!("DLAND_shot_{}.png", unix_now_ms()));
            if write_file_atomic(&file_path, &res.png_bytes).is_ok() {
                Some(file_path)
            } else {
                res.drag_file_path.clone()
            }
        } else {
            res.drag_file_path.clone()
        };

        self.screenshot_drag_file = res.drag_file_path.or_else(|| gallery_path.clone());

        if let Some(ref gp) = gallery_path
            && let Some(entry_id) = self.shelf.push_screenshot(
                &gp.to_string_lossy(),
                res.width,
                res.height,
                unix_now_secs(),
            )
        {
            if let Some(thumb) = self.screenshot_thumb.clone() {
                self.gallery_thumbs.insert(entry_id, thumb);
            }
            let valid_ids: Vec<u64> = self.shelf.screenshots.iter().map(|s| s.id).collect();
            self.gallery_thumbs.retain(|k, _| valid_ids.contains(k));
            self.storage_pagers
                .reset_panel(StoragePanelKind::Screenshots);
            self.save_shelf_dpapi();
        }

        let title = match self.config.language {
            UiLanguage::Zh => format!("截图 {}×{}", res.width, res.height),
            UiLanguage::En => format!("Shot {}×{}", res.width, res.height),
        };
        let saved = res.saved_path.is_some();
        let copied = res.copied_to_clipboard;
        let copy_failed = res.copy_attempted && !copied;
        let has_drag = self.screenshot_drag_file.is_some();
        let subtitle = if pinned {
            match (self.config.language, pin_failed, has_drag) {
                (UiLanguage::Zh, true, _) => "置顶贴图失败",
                (UiLanguage::Zh, false, true) => "已置顶贴图 · 拖拽分享",
                (UiLanguage::Zh, false, false) => "已置顶贴图",
                (UiLanguage::En, true, _) => "Pin window failed",
                (UiLanguage::En, false, true) => "Pinned · Drag out",
                (UiLanguage::En, false, false) => "Pinned to screen",
            }
        } else {
            match (
                self.config.language,
                res.save_attempted && res.save_failed,
                saved,
                copied,
                copy_failed,
                has_drag,
            ) {
                (UiLanguage::Zh, true, _, true, _, _) => "保存失败 · 已复制",
                (UiLanguage::Zh, true, _, false, true, _) => "保存与复制均失败",
                (UiLanguage::Zh, true, _, false, false, true) => "保存失败 · 拖拽分享",
                (UiLanguage::Zh, true, _, false, false, false) => "保存文件失败",
                (UiLanguage::Zh, false, true, _, _, true) => "已保存 · 拖拽分享",
                (UiLanguage::Zh, false, true, _, _, false) => "已保存文件",
                (UiLanguage::Zh, false, false, true, _, true) => "已复制 · 拖拽分享",
                (UiLanguage::Zh, false, false, true, _, false) => "已复制到剪贴板",
                (UiLanguage::Zh, false, false, false, _, true) => "复制失败 · 拖拽分享",
                (UiLanguage::Zh, false, false, false, _, false) => "剪贴板写入失败",
                (UiLanguage::En, true, _, true, _, _) => "Save failed · Copied",
                (UiLanguage::En, true, _, false, true, _) => "Save & copy failed",
                (UiLanguage::En, true, _, false, false, true) => "Save failed · Drag out",
                (UiLanguage::En, true, _, false, false, false) => "Save to file failed",
                (UiLanguage::En, false, true, _, _, true) => "Saved · Drag out",
                (UiLanguage::En, false, true, _, _, false) => "Saved to file",
                (UiLanguage::En, false, false, true, _, true) => "Copied · Drag out",
                (UiLanguage::En, false, false, true, _, false) => "Copied to clipboard",
                (UiLanguage::En, false, false, false, _, true) => "Copy failed · Drag out",
                (UiLanguage::En, false, false, false, _, false) => "Clipboard copy failed",
            }
        };

        let mut act =
            IslandActivity::new(format!("shot:{}", self.screenshot_rev), "screenshot", title);
        act.priority = ActivityPriority::High;
        act.glyph = "\u{EB9F}".to_string();
        act.subtitle = Some(subtitle.to_string());
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(12_000);

        if self.is_hidden {
            self.is_hidden = false;
            self.update_visibility(out);
        }
        // Automatically switch active module to Screenshots whenever a new screenshot lands.
        if self.config.screenshot.enabled {
            self.active_panel = ExpandedPanel::Screenshots;
        }
        let now_ms = self.now_ms();
        if self.scheduler.upsert("screenshot", act, now_ms).is_some() {
            if matches!(
                self.animator.visual_state(),
                IslandVisualState::Dot | IslandVisualState::Pill
            ) {
                let target_w = self.compute_pill_target_width();
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            self.sync_expiry_timer(out);
            self.notify_visual_change(out);
        }

        // Launch the sweeping S-curve fly-in animation from the screenshot region into the island!
        let thumb_clone = self.screenshot_thumb.clone();
        self.start_fly_in(
            FlyInKind::Screenshot {
                accent: Rgba::rgb(0x10, 0xE8, 0x8A),
            },
            selection_px,
            thumb_clone.as_ref(),
        );
        out.raise_topmost = true;
    }

    fn handle_screenshot_outcome(&mut self, outcome: ScreenshotOutcome, out: &mut PendingActions) {
        match outcome {
            ScreenshotOutcome::Completed(res) => {
                self.present_screenshot_capsule(*res, false, false, out);
            }
            ScreenshotOutcome::Pinned {
                mut result,
                raw_unbeautified,
                beautified,
                beautify_preset,
            } => {
                let shot_cfg = self.config.screenshot.clone();
                let lang = self.config.language;
                // Move pixel ownership into PinManager (zero 32MB+ clone); when beautified,
                // hand over the raw un-beautified pixels so the pin menu stays 100% reversible.
                let (pin_w, pin_h, pin_bgra) = if let Some((rw, rh, rbgra)) = raw_unbeautified {
                    (rw, rh, rbgra)
                } else {
                    (
                        result.width,
                        result.height,
                        std::mem::take(&mut result.bgra),
                    )
                };
                let pin_failed = self
                    .pins
                    .pin_image(
                        result.selection_px.x,
                        result.selection_px.y,
                        pin_w,
                        pin_h,
                        pin_bgra,
                        beautified,
                        beautify_preset,
                        &shot_cfg,
                        lang,
                    )
                    .is_err();
                self.present_screenshot_capsule(*result, true, pin_failed, out);
            }
            ScreenshotOutcome::OcrExtracted {
                text,
                qr_count,
                copied,
            } => {
                if self.is_hidden {
                    self.is_hidden = false;
                    self.update_visibility(out);
                }
                let chars = text.chars().count();
                let (glyph, msg) = match (self.config.language, copied, qr_count > 0) {
                    (UiLanguage::Zh, true, true) => (
                        "\u{E8C8}",
                        format!("已复制 {chars} 字（含 {qr_count} 个二维码）"),
                    ),
                    (UiLanguage::Zh, true, false) => ("\u{E8C8}", format!("OCR 已复制 {chars} 字")),
                    (UiLanguage::Zh, false, _) => ("\u{E7BA}", "OCR 文本写入剪贴板失败".into()),
                    (UiLanguage::En, true, true) => {
                        ("\u{E8C8}", format!("Copied {chars} chars ({qr_count} QR)"))
                    }
                    (UiLanguage::En, true, false) => {
                        ("\u{E8C8}", format!("OCR copied {chars} chars"))
                    }
                    (UiLanguage::En, false, _) => ("\u{E7BA}", "OCR clipboard copy failed".into()),
                };
                self.show_transient_notice("shot:ocr", glyph, &msg, out);
            }
            ScreenshotOutcome::ColorCopied { text, copied, .. } => {
                if self.is_hidden {
                    self.is_hidden = false;
                    self.update_visibility(out);
                }
                let (glyph, msg) = match (self.config.language, copied) {
                    (UiLanguage::Zh, true) => ("\u{EF3C}", format!("已取色 {text}")),
                    (UiLanguage::Zh, false) => ("\u{E7BA}", format!("取色复制失败 {text}")),
                    (UiLanguage::En, true) => ("\u{EF3C}", format!("Copied {text}")),
                    (UiLanguage::En, false) => ("\u{E7BA}", format!("Copy failed ({text})")),
                };
                self.show_transient_notice("shot:color", glyph, &msg, out);
            }
            ScreenshotOutcome::Cancelled => {}
        }
    }

    fn handle_tray_command(&mut self, cmd: TrayCommand, out: &mut PendingActions) {
        match cmd {
            TrayCommand::Screenshot => self.handle_hotkey(HotkeyKind::Screenshot, out),
            TrayCommand::ScreenshotDelayed => {
                self.handle_hotkey(HotkeyKind::ScreenshotDelayed, out)
            }
            TrayCommand::ScreenshotRepeatLast => {
                self.handle_hotkey(HotkeyKind::ScreenshotRepeatLast, out)
            }
            TrayCommand::ScreenshotPinClipboard => {
                self.handle_hotkey(HotkeyKind::ScreenshotPinClipboard, out)
            }
            TrayCommand::CloseAllPins => {
                self.pins.close_all();
                let msg = match self.config.language {
                    UiLanguage::Zh => "已关闭全部贴图窗口",
                    UiLanguage::En => "Closed all pin windows",
                };
                self.show_transient_notice("shot:pins:closed", "\u{E711}", msg, out);
            }
            TrayCommand::ToggleHideIsland => {
                self.is_hidden = !self.is_hidden;
                self.update_visibility(out);
            }
            TrayCommand::OpenSettings => self.handle_hotkey(HotkeyKind::Settings, out),
            TrayCommand::Exit => {
                out.destroy_window = true;
            }
        }
    }

    fn screen_to_dip(&self, x_screen: i32, y_screen: i32) -> (f64, f64) {
        let mut pt = POINT {
            x: x_screen,
            y: y_screen,
        };
        let _ = unsafe { ScreenToClient(self.hwnd, &mut pt) };
        let scale = self.effective_scale();
        if scale <= 0.0 {
            (pt.x as f64, pt.y as f64)
        } else {
            (pt.x as f64 / scale, pt.y as f64 / scale)
        }
    }

    fn client_to_dip(&self, x_client: i32, y_client: i32) -> (f64, f64) {
        let scale = self.effective_scale();
        if scale <= 0.0 {
            (x_client as f64, y_client as f64)
        } else {
            (x_client as f64 / scale, y_client as f64 / scale)
        }
    }

    fn check_fullscreen(&mut self, out: &mut PendingActions) {
        if self.is_capturing {
            return;
        }
        let next_yield =
            should_yield_to_fullscreen(self.hwnd, self.config.fullscreen_behavior, None);
        if next_yield != self.is_yielding_fullscreen {
            self.is_yielding_fullscreen = next_yield;
            self.update_visibility(out);
        } else if !self.is_hidden && !self.is_yielding_fullscreen {
            out.raise_topmost = true;
        }
    }

    fn sample_contrast(&mut self, _out: &mut PendingActions) {
        if self.config.surface_theme != SurfaceThemeMode::Auto
            || self.is_hidden
            || self.is_yielding_fullscreen
            || self.is_currently_animating()
        {
            return;
        }
        let Some(sampler) = &self.backdrop else {
            return;
        };
        let scale = self.effective_scale();
        let body = self.animator.body_rect();
        let island_px = RectI32::new(
            self.window_rect_px.x + (body.left * scale).round() as i32,
            self.window_rect_px.y + (body.top * scale).round() as i32,
            (body.width() * scale).round() as i32,
            (body.height() * scale).round() as i32,
        );
        sampler.request_sample(island_px, self.active_monitor_rect);
    }

    fn on_backdrop_luminance(&mut self, out: &mut PendingActions) {
        let Some(luma) = self
            .backdrop
            .as_ref()
            .and_then(AsyncBackdropSampler::take_latest_luminance)
        else {
            return;
        };
        if self.config.surface_theme != SurfaceThemeMode::Auto
            || self.is_hidden
            || self.is_yielding_fullscreen
        {
            return;
        }
        let before = self.contrast.is_light_surface();
        let after = self.contrast.update(luma);
        let want_fast = self.contrast.has_pending_flip();
        if want_fast != self.contrast_fast_mode {
            self.contrast_fast_mode = want_fast;
            if self.contrast_timer_active {
                out.timers_to_set.push((
                    TIMER_CONTRAST,
                    if want_fast {
                        CONTRAST_FAST_INTERVAL_MS
                    } else {
                        CONTRAST_INTERVAL_MS
                    },
                ));
            }
        }
        if after != before {
            let _ = self.render_now();
        }
    }

    fn on_volume_watch_event(&mut self, out: &mut PendingActions) {
        let Some(ev) = self
            .volume_watcher
            .as_ref()
            .and_then(VolumeWatcher::take_latest)
        else {
            return;
        };
        if let Some(devices) = ev.devices {
            self.audio_devices = devices;
        }
        if ev.device_switched {
            self.media.notify_audio_device_changed();
        }
        let now_ms = self.now_ms();
        let lang = self.config.language;
        if !self.config.is_provider_enabled("volume", true) {
            if self.scheduler.clear("volume", now_ms).is_some()
                && !self.is_hidden
                && !self.is_yielding_fullscreen
            {
                self.sync_scheduler_geometry(false);
                self.notify_visual_change(out);
            }
            return;
        }
        let visible = !self.is_hidden && !self.is_yielding_fullscreen;
        let act = self.volume.update_sample(ev.snapshot, lang);
        if !visible {
            // Silently keep baseline snapshot in sync without waking the renderer while hidden.
            return;
        }
        let mut visual_dirty = ev.device_switched;
        let mut wake_from_dot = false;
        if let Some(act) = act
            && self.scheduler.upsert("volume", act, now_ms).is_some()
        {
            visual_dirty = true;
            wake_from_dot = true;
        }
        if visual_dirty {
            self.sync_expiry_timer(out);
            self.sync_scheduler_geometry(wake_from_dot);
            self.notify_visual_change(out);
        }
    }

    fn on_privacy_watch_event(&mut self, out: &mut PendingActions) {
        let Some(priv_snap) = self
            .privacy_watcher
            .as_ref()
            .and_then(PrivacyWatcher::take_latest)
        else {
            return;
        };
        let now_ms = self.now_ms();
        let lang = self.config.language;
        if !self.config.is_provider_enabled("privacy", true) {
            if self.scheduler.clear("privacy", now_ms).is_some()
                && !self.is_hidden
                && !self.is_yielding_fullscreen
            {
                self.sync_scheduler_geometry(false);
                self.notify_visual_change(out);
            }
            return;
        }
        let visible = !self.is_hidden && !self.is_yielding_fullscreen;
        let (prev_mic, prev_cam) = {
            let p = self.privacy.snapshot();
            (p.mic_active, p.cam_active)
        };
        let (next_mic, next_cam) = (priv_snap.mic_active, priv_snap.cam_active);
        let act = self.privacy.update_sample(priv_snap, lang);
        if !visible {
            return;
        }
        let mut visual_dirty = prev_mic != next_mic || prev_cam != next_cam;
        let mut wake_from_dot = false;
        if let Some(act) = act {
            let _ = self.scheduler.upsert("privacy", act, now_ms);
            visual_dirty = true;
            wake_from_dot = true;
        }
        if visual_dirty {
            self.sync_expiry_timer(out);
            self.sync_scheduler_geometry(wake_from_dot);
            self.notify_visual_change(out);
        }
    }

    fn on_network_watch_event(&mut self, out: &mut PendingActions) {
        let Some(net_state) = self
            .network_watcher
            .as_ref()
            .and_then(NetworkWatcher::take_latest)
        else {
            return;
        };
        let now_ms = self.now_ms();
        let lang = self.config.language;
        if !self.config.is_provider_enabled("network", true) {
            if self.scheduler.clear("network", now_ms).is_some()
                && !self.is_hidden
                && !self.is_yielding_fullscreen
            {
                self.sync_scheduler_geometry(false);
                self.notify_visual_change(out);
            }
            return;
        }
        let visible = !self.is_hidden && !self.is_yielding_fullscreen;
        let act = self.network.update_sample(net_state, lang);
        if !visible {
            return;
        }
        if let Some(act) = act
            && self.scheduler.upsert("network", act, now_ms).is_some()
        {
            self.sync_expiry_timer(out);
            self.sync_scheduler_geometry(true);
            self.notify_visual_change(out);
        }
    }

    fn on_shelf_expiry_timer(&mut self, out: &mut PendingActions) {
        out.timers_to_kill.push(TIMER_SHELF_EXPIRY);
        self.shelf_expiry_deadline_secs = None;
        if self.config.shelf_enabled && self.shelf.prune_expired(&self.config, unix_now_secs()) {
            self.clamp_storage_pagers();
            self.save_shelf_dpapi();
            if !self.is_hidden && !self.is_yielding_fullscreen {
                self.notify_visual_change(out);
            }
        }
        self.sync_shelf_expiry_timer(out);
    }

    fn save_shelf_dpapi(&self) {
        let _ = clipboard::win32::save_store_dpapi(&self.shelf, &self.shelf_path);
    }

    fn open_or_toggle_panel(&mut self, panel: ExpandedPanel, out: &mut PendingActions) {
        if self.is_hidden {
            self.is_hidden = false;
            self.update_visibility(out);
        }
        let rm = self.reduced_motion;
        let already_showing = self.animator.visual_state() == IslandVisualState::Expanded
            && self.resolve_expanded_panel() == panel;
        // Keep `active_panel` sticky on collapse so the Pill stays on the user's selected view
        // (e.g. Music, Weather, Screenshots, Clipboard, Files, AGY) instead of jumping back to Date.
        self.active_panel = panel;
        if already_showing {
            self.expanded_by_hover = false;
            let target_w = self.compute_pill_target_width();
            self.animator
                .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
        } else {
            self.expanded_by_hover = false;
            self.wake_from_dot_if_needed();
            if panel == ExpandedPanel::Weather {
                self.weather
                    .maybe_refresh(&self.config, unix_now_secs(), true);
            } else if panel == ExpandedPanel::Media {
                self.audio_devices = dland_providers::volume::win32::list_audio_output_devices();
            } else if panel == ExpandedPanel::AgyQuota {
                self.agy.maybe_refresh(&self.config, unix_now_secs(), true);
            } else if panel == ExpandedPanel::Screenshots {
                self.storage_pagers
                    .reset_panel(StoragePanelKind::Screenshots);
                self.ensure_gallery_thumbs_loaded();
            } else if panel == ExpandedPanel::ShelfClipboard {
                self.storage_pagers.reset_panel(StoragePanelKind::Clipboard);
            } else if panel == ExpandedPanel::ShelfFiles {
                self.storage_pagers.reset_panel(StoragePanelKind::Files);
            }
            self.animator.set_visual_state(
                IslandVisualState::Expanded,
                EXPANDED_DEFAULT_WIDTH_DIP,
                false,
                rm,
            );
        }
        self.notify_visual_change(out);
    }

    fn poll_m4_providers(&mut self, out: &mut PendingActions) {
        self.m4_poll_tick = self.m4_poll_tick.wrapping_add(1);
        let now_ms = self.now_ms();
        let now_unix_secs = unix_now_secs();
        let now_unix_ms = unix_now_ms();
        let lang = self.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let mut media_changed = false;

        let visible = !self.is_hidden && !self.is_yielding_fullscreen;
        if visible {
            // 1. Power / Battery / Win11 Energy Saver (single fast kernel struct read)
            if self.config.is_provider_enabled("power", true) {
                if let Some(snap) = dland_providers::power::win32::sample_power_status()
                    && let Some((_ev, act)) = self.power.update_sample(snap, lang)
                    && self.scheduler.upsert("power", act, now_ms).is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else if self.scheduler.clear("power", now_ms).is_some() {
                visual_dirty = true;
            }

            // 2. CapsLock / NumLock side alerts (in-process key state read)
            if self.config.is_provider_enabled("side_alerts", true) {
                let lock_snap = dland_providers::side_alerts::win32::sample_lock_keys();
                if let Some(act) = self.side_alerts.update_sample(lock_snap, lang)
                    && self.scheduler.upsert("side_alerts", act, now_ms).is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else if self.scheduler.clear("side_alerts", now_ms).is_some() {
                visual_dirty = true;
            }

            // 6. Media (GSMTC + opt-in Lyrics + playback-only WASAPI FFT)
            let was_playing = self
                .media
                .latest()
                .is_some_and(|s| s.playback == MediaPlaybackState::Playing);
            let is_headphone = self.current_output_is_headphone();
            media_changed = self.media.poll_updates(&self.config, is_headphone);
            let now_playing = self
                .media
                .latest()
                .is_some_and(|s| s.playback == MediaPlaybackState::Playing);
            if !was_playing && now_playing && self.config.media_enabled {
                let _ = self.scheduler.clear("screenshot", now_ms);
                self.active_panel = ExpandedPanel::Media;
                visual_dirty = true;
            }
            let cover_mismatch = self
                .media
                .latest()
                .is_some_and(|s| s.cover.is_some() != self.cover_thumb.is_some());
            if media_changed || cover_mismatch {
                self.sync_media_cover_cache();
            }
            self.last_media_lyric_pair = self.media.current_lyric_pair(&self.config, now_unix_ms);
            if let Some(media_act) = self.media.to_activity(&self.config, now_unix_ms) {
                if self.scheduler.upsert("media", media_act, now_ms).is_some() {
                    visual_dirty = true;
                }
            } else if self.scheduler.clear("media", now_ms).is_some() {
                if self.active_panel == ExpandedPanel::Media
                    && self.animator.visual_state() != IslandVisualState::Expanded
                {
                    self.active_panel = ExpandedPanel::Auto;
                }
                visual_dirty = true;
            }

            // 7. Opt-in Open-Meteo Weather (0 requests when weather_enabled == false)
            self.weather
                .maybe_refresh(&self.config, now_unix_secs, false);
            if self.weather.poll_updates() {
                visual_dirty = true;
            }
            if self.config.weather_enabled {
                if let Some(w_act) = self.weather.to_activity(lang)
                    && self.scheduler.upsert("weather", w_act, now_ms).is_some()
                {
                    visual_dirty = true;
                }
            } else if self.scheduler.clear("weather", now_ms).is_some() {
                visual_dirty = true;
            }

            // 8. Local Read-Only Antigravity (AGY) Quota / Context / Checklist Monitor
            if !self.config.providers.contains_key("agy_quota")
                && self.agy.refresh_local_install_if_due(now_unix_secs, false)
            {
                self.toolbar_ids = self.compute_toolbar_ids();
                visual_dirty = true;
            }
            let agy_enabled = self
                .config
                .is_provider_enabled("agy_quota", self.agy.has_local_install());
            if agy_enabled {
                self.agy.maybe_refresh(&self.config, now_unix_secs, false);
                if self.agy.poll_updates() {
                    self.toolbar_ids = self.compute_toolbar_ids();
                    visual_dirty = true;
                }
                if let Some(run_act) = self.agy.to_running_activity(lang) {
                    if self
                        .scheduler
                        .upsert("agy_quota", run_act, now_ms)
                        .is_some()
                    {
                        visual_dirty = true;
                    }
                } else if self.scheduler.clear("agy_quota", now_ms).is_some() {
                    visual_dirty = true;
                }
                if let Some(alert_act) = self.agy.take_critical_alert(lang)
                    && self
                        .scheduler
                        .upsert("agy_alert", alert_act, now_ms)
                        .is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else {
                self.agy.clear();
                if self.scheduler.clear("agy_quota", now_ms).is_some() {
                    visual_dirty = true;
                }
                if self.scheduler.clear("agy_alert", now_ms).is_some() {
                    visual_dirty = true;
                }
            }
        } else {
            self.media.set_loopback_active(false);
        }

        self.sync_poll_timers(out);
        self.sync_expiry_timer(out);

        if visual_dirty || media_changed {
            self.sync_scheduler_geometry(wake_from_dot);
            self.notify_visual_change(out);
        }
    }

    fn sync_media_cover_cache(&mut self) {
        let Some(snap) = self.media.latest() else {
            self.cover_thumb = None;
            self.cover_key.clear();
            return;
        };
        let key = format!("{}|{}|{}", snap.source_app_id, snap.title, snap.artist);
        if key == self.cover_key && self.cover_thumb.is_some() == snap.cover.is_some() {
            return;
        }
        self.cover_key = key;
        if let Some(cover) = &snap.cover {
            self.cover_rev = self.cover_rev.saturating_add(1);
            self.cover_thumb = Some(ThumbnailPreview {
                revision: self.cover_rev,
                width: cover.width,
                height: cover.height,
                bgra: Arc::from(cover.bgra_premul.clone()),
            });
        } else {
            self.cover_thumb = None;
        }
    }

    fn poll_media_spectrum_tick(&mut self, out: &mut PendingActions) {
        let is_headphone = self.current_output_is_headphone();
        let media_changed = self.media.poll_updates(&self.config, is_headphone);
        let cover_mismatch = self
            .media
            .latest()
            .is_some_and(|s| s.cover.is_some() != self.cover_thumb.is_some());
        if media_changed || cover_mismatch {
            self.sync_media_cover_cache();
        }

        let now_unix_ms = unix_now_ms();
        let cur_lyric_pair = self.media.current_lyric_pair(&self.config, now_unix_ms);
        let lyric_changed = cur_lyric_pair != self.last_media_lyric_pair;
        if lyric_changed {
            self.last_media_lyric_pair = cur_lyric_pair;
        }

        if media_changed || lyric_changed {
            let now_ms = self.now_ms();
            let sched_changed =
                if let Some(media_act) = self.media.to_activity(&self.config, now_unix_ms) {
                    self.scheduler.upsert("media", media_act, now_ms).is_some()
                } else {
                    self.scheduler.clear("media", now_ms).is_some()
                };
            if sched_changed {
                self.mark_frame_start();
                self.sync_scheduler_geometry(false);
                self.queue_region_if_changed(out);
            }
        }

        self.sync_poll_timers(out);
        if (media_changed || lyric_changed || cover_mismatch)
            && !self.is_hidden
            && !self.is_yielding_fullscreen
        {
            let _ = self.render_now();
        }
    }

    fn on_clipboard_update(&mut self, out: &mut PendingActions) {
        if !self.config.shelf_enabled || self.is_capturing {
            return;
        }
        let seq = clipboard::win32::clipboard_sequence_number();
        if self.shelf.consume_self_write(seq) {
            return;
        }
        let now_secs = unix_now_secs();
        // Clipboard history captures copied TEXT only; File Shelf (中转站) is populated strictly
        // by files manually dragged and dropped onto the Dynamic Island.
        let copied_preview = match clipboard::win32::read_clipboard_payload(self.hwnd) {
            clipboard::win32::ClipboardPayload::Text(text) => {
                if self.shelf.push_text(&text, now_secs) {
                    self.shelf
                        .clipboard
                        .first()
                        .map(|e| e.preview.chars().take(34).collect::<String>())
                } else {
                    None
                }
            }
            clipboard::win32::ClipboardPayload::Files(_)
            | clipboard::win32::ClipboardPayload::Empty => None,
        };
        if let Some(preview) = copied_preview {
            self.shelf.prune_expired(&self.config, now_secs);
            self.storage_pagers.reset_panel(StoragePanelKind::Clipboard);
            self.save_shelf_dpapi();
            self.sync_shelf_expiry_timer(out);

            // Launch sweeping S-curve fly-in animation from cursor into the Dynamic Island!
            if !self.is_hidden && !self.is_yielding_fullscreen {
                let (cx, cy) = get_cursor_pos().unwrap_or((
                    self.window_rect_px.x + self.window_rect_px.width / 2,
                    self.window_rect_px.y + 420,
                ));
                let scale = self.effective_scale();
                let pw = (178.0 * scale).round() as i32;
                let ph = (42.0 * scale).round() as i32;
                let start_px = RectI32::new(cx - pw / 2, cy - ph / 2, pw, ph);
                self.start_fly_in(
                    FlyInKind::ClipboardText {
                        preview,
                        accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                    },
                    start_px,
                    None,
                );
                out.raise_topmost = true;
            }

            // Automatically switch active module to Clipboard History so the island immediately
            // reflects the freshly copied text (both in Pill and Expanded states).
            let _ = self.scheduler.clear("screenshot", self.now_ms());
            self.active_panel = ExpandedPanel::ShelfClipboard;
            if self.animator.visual_state() == IslandVisualState::Expanded {
                self.notify_visual_change(out);
            } else {
                let target_w = self.compute_pill_target_width();
                let rm = self.reduced_motion;
                self.animator
                    .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
                self.notify_visual_change(out);
            }
        }
    }

    fn on_device_change(&mut self, wparam: usize, lparam: isize, out: &mut PendingActions) {
        if !self.config.is_provider_enabled("usb", true) {
            return;
        }
        let events = dland_providers::usb::win32::parse_wm_devicechange(wparam, lparam);
        let now_ms = self.now_ms();
        let mut dirty = false;
        for ev in &events {
            let act = self.usb.on_volume_event(ev, self.config.language);
            if self.scheduler.upsert("usb", act, now_ms).is_some() {
                dirty = true;
            }
        }
        if dirty {
            if self.is_hidden {
                self.is_hidden = false;
                self.update_visibility(out);
            }
            self.sync_scheduler_geometry(true);
            self.sync_expiry_timer(out);
            self.notify_visual_change(out);
        }
    }

    fn on_mouse_wheel(
        &mut self,
        delta: i16,
        axis: WheelAxis,
        cursor_dip: (f64, f64),
        out: &mut PendingActions,
    ) -> bool {
        if let Some(panel) = should_route_wheel_to_storage_panel(
            self.animator.visual_state(),
            self.active_storage_panel(),
            self.animator.body_rect(),
            cursor_dip,
            self.pending_drag_start.is_some(),
        ) {
            let (total, page_size) = match panel {
                StoragePanelKind::Clipboard => (self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS),
                StoragePanelKind::Files => (self.shelf.files.len(), SHELF_VISIBLE_ROWS),
                StoragePanelKind::Screenshots => (
                    self.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                ),
            };
            if self
                .storage_pagers
                .pager_mut(panel)
                .apply_wheel(delta, axis, total, page_size)
            {
                if panel == StoragePanelKind::Screenshots {
                    self.ensure_gallery_thumbs_loaded();
                }
                let _ = self.render_now();
            }
            return true;
        }

        if axis != WheelAxis::Vertical {
            return false;
        }
        if !self.config.is_provider_enabled("volume", true) {
            return true;
        }
        let step = if delta > 0 { 0.04 } else { -0.04 };
        if let Some(snap) = dland_providers::volume::win32::step_master_volume(step)
            && let Some(act) = self.volume.update_sample(snap, self.config.language)
        {
            let now_ms = self.now_ms();
            if self.scheduler.upsert("volume", act, now_ms).is_some() {
                self.sync_scheduler_geometry(true);
                self.sync_expiry_timer(out);
                self.notify_visual_change(out);
            }
        }
        true
    }

    fn copy_stored_screenshot_to_clipboard(&mut self, path: &PathBuf, out: &mut PendingActions) {
        let Ok(png_bytes) = std::fs::read(path) else {
            let msg = match self.config.language {
                UiLanguage::Zh => "截图文件不存在",
                UiLanguage::En => "Screenshot file missing",
            };
            self.show_transient_notice("shot:copy:miss", "\u{E7BA}", msg, out);
            return;
        };
        let Ok((w, h, bgra)) = decode_image_wic(&png_bytes) else {
            let msg = match self.config.language {
                UiLanguage::Zh => "无法读取截图图片",
                UiLanguage::En => "Failed to decode screenshot",
            };
            self.show_transient_notice("shot:copy:err", "\u{E7BA}", msg, out);
            return;
        };
        if copy_image_to_clipboard(Some(self.hwnd), w, h, &bgra, &png_bytes).is_ok() {
            let seq = clipboard::win32::clipboard_sequence_number();
            self.shelf.record_self_write_sequence(seq);
            self.animator
                .trigger_absorption(Rgba::rgb(0x10, 0xE8, 0x8A), self.reduced_motion);
            let msg = match self.config.language {
                UiLanguage::Zh => format!("已复制截图 {w}×{h}"),
                UiLanguage::En => format!("Copied screenshot {w}×{h}"),
            };
            self.show_transient_notice("shot:copy:ok", "\u{E8C8}", &msg, out);
        }
    }

    /// Right-clicking a File Shelf row or Screenshot Gallery card reveals the file in Explorer
    /// instead of toggling the quick-launch toolbar.
    fn handle_expanded_right_click(&mut self, xd: f64, yd: f64) -> bool {
        if self.animator.visual_state() != IslandVisualState::Expanded {
            return false;
        }
        let body = self.animator.body_rect();
        match self.resolve_expanded_panel() {
            ExpandedPanel::ShelfFiles => {
                let range = self
                    .storage_pagers
                    .files
                    .visible_range(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                for (idx, row) in layout.rows.iter().enumerate() {
                    if row.row.contains(xd, yd)
                        && let Some(entry) = self.shelf.files.get(range.start + idx)
                    {
                        let _ = clipboard::win32::reveal_file_in_explorer(&entry.path);
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::Screenshots => {
                let range = self.storage_pagers.screenshots.visible_range(
                    self.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                );
                let layout = compute_screenshot_gallery_layout(body, range.len());
                for (idx, card) in layout.cards.iter().enumerate() {
                    if card.card.contains(xd, yd)
                        && let Some(entry) = self.shelf.screenshots.get(range.start + idx)
                    {
                        let _ = clipboard::win32::reveal_file_in_explorer(&entry.path);
                        return true;
                    }
                }
                false
            }
            _ => false,
        }
    }

    /// Handles clicks on interactive controls inside expanded Media, Screenshot Gallery, or Shelf cards.
    /// Returns `true` if a sub-control consumed the click (so the island stays expanded).
    fn handle_expanded_body_click(
        &mut self,
        x_px: i32,
        y_px: i32,
        xd: f64,
        yd: f64,
        out: &mut PendingActions,
    ) -> bool {
        if self.animator.visual_state() != IslandVisualState::Expanded {
            return false;
        }
        let body = self.animator.body_rect();
        match self.resolve_expanded_panel() {
            ExpandedPanel::Media => {
                let mc = compute_media_controls_layout(body);
                if mc.prev.contains(xd, yd) {
                    self.media.send_command(MediaCommand::Previous);
                    return true;
                }
                if mc.play_pause.contains(xd, yd) {
                    self.media.send_command(MediaCommand::PlayPause);
                    return true;
                }
                if mc.next.contains(xd, yd) {
                    self.media.send_command(MediaCommand::Next);
                    return true;
                }
                if mc.output_pill.contains(xd, yd) {
                    self.cycle_audio_output_device(out);
                    return true;
                }
                false
            }
            ExpandedPanel::Screenshots => {
                let range = self.storage_pagers.screenshots.visible_range(
                    self.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                );
                let layout = compute_screenshot_gallery_layout(body, range.len());
                if layout.clear_btn.contains(xd, yd) {
                    if self.shelf.clear_unpinned_screenshots() {
                        let keep: Vec<u64> = self.shelf.screenshots.iter().map(|s| s.id).collect();
                        self.gallery_thumbs.retain(|k, _| keep.contains(k));
                        if self.shelf.screenshots.is_empty() {
                            let _ = self.scheduler.clear("screenshot", self.now_ms());
                        }
                        self.storage_pagers.screenshots.clamp(
                            self.shelf.screenshots.len(),
                            SCREENSHOT_GALLERY_VISIBLE_CARDS,
                        );
                        self.ensure_gallery_thumbs_loaded();
                        self.save_shelf_dpapi();
                        let _ = self.render_now();
                    }
                    return true;
                }
                for (idx, card) in layout.cards.iter().enumerate() {
                    let Some(entry) = self.shelf.screenshots.get(range.start + idx).cloned() else {
                        continue;
                    };
                    if card.pin_btn.contains(xd, yd) {
                        self.shelf.toggle_pin_screenshot(entry.id);
                        self.save_shelf_dpapi();
                        let _ = self.render_now();
                        return true;
                    }
                    if card.del_btn.contains(xd, yd) {
                        self.shelf.delete_screenshot(entry.id);
                        self.gallery_thumbs.remove(&entry.id);
                        if self.shelf.screenshots.is_empty() {
                            let _ = self.scheduler.clear("screenshot", self.now_ms());
                        }
                        self.storage_pagers.screenshots.clamp(
                            self.shelf.screenshots.len(),
                            SCREENSHOT_GALLERY_VISIBLE_CARDS,
                        );
                        self.ensure_gallery_thumbs_loaded();
                        self.save_shelf_dpapi();
                        let _ = self.render_now();
                        return true;
                    }
                    if card.card.contains(xd, yd) {
                        let path = PathBuf::from(&entry.path);
                        self.pending_drag_start = Some((x_px, y_px));
                        self.pending_drag_file = Some(path.clone());
                        self.pending_click_action = Some(PendingClickAction::CopyScreenshot(path));
                        out.set_capture = true;
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::ShelfClipboard => {
                let range = self
                    .storage_pagers
                    .clipboard
                    .visible_range(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                if layout.clear_btn.contains(xd, yd) {
                    if self.shelf.clear_unpinned_clipboard() {
                        self.storage_pagers
                            .clipboard
                            .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                        self.save_shelf_dpapi();
                        self.sync_shelf_expiry_timer(out);
                        let _ = self.render_now();
                    }
                    return true;
                }
                for (idx, row) in layout.rows.iter().enumerate() {
                    let Some(entry) = self.shelf.clipboard.get(range.start + idx).cloned() else {
                        continue;
                    };
                    if row.pin_btn.contains(xd, yd) {
                        self.shelf.toggle_pin_clipboard(entry.id);
                        self.save_shelf_dpapi();
                        self.sync_shelf_expiry_timer(out);
                        let _ = self.render_now();
                        return true;
                    }
                    if row.del_btn.contains(xd, yd) {
                        self.shelf.delete_clipboard(entry.id);
                        self.storage_pagers
                            .clipboard
                            .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                        self.save_shelf_dpapi();
                        self.sync_shelf_expiry_timer(out);
                        let _ = self.render_now();
                        return true;
                    }
                    if row.row.contains(xd, yd) {
                        if let Ok(seq) =
                            clipboard::win32::write_text_to_clipboard(self.hwnd, &entry.text)
                        {
                            self.shelf.record_self_write_sequence(seq);
                            self.animator.trigger_absorption(
                                Rgba::rgb(0x38, 0xBD, 0xF8),
                                self.reduced_motion,
                            );
                            let msg = match self.config.language {
                                UiLanguage::Zh => "已恢复到剪贴板",
                                UiLanguage::En => "Restored to clipboard",
                            };
                            self.show_transient_notice("shelf:copy", "\u{E8C8}", msg, out);
                        }
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::ShelfFiles => {
                let range = self
                    .storage_pagers
                    .files
                    .visible_range(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                if layout.clear_btn.contains(xd, yd) {
                    if self.shelf.clear_unpinned_files() {
                        self.storage_pagers
                            .files
                            .clamp(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                        self.save_shelf_dpapi();
                        self.sync_shelf_expiry_timer(out);
                        let _ = self.render_now();
                    }
                    return true;
                }
                for (idx, row) in layout.rows.iter().enumerate() {
                    let Some(entry) = self.shelf.files.get(range.start + idx).cloned() else {
                        continue;
                    };
                    if row.pin_btn.contains(xd, yd) {
                        self.shelf.toggle_pin_file(entry.id);
                        self.save_shelf_dpapi();
                        self.sync_shelf_expiry_timer(out);
                        let _ = self.render_now();
                        return true;
                    }
                    if row.del_btn.contains(xd, yd) {
                        self.shelf.delete_file(entry.id);
                        self.storage_pagers
                            .files
                            .clamp(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                        self.save_shelf_dpapi();
                        self.sync_shelf_expiry_timer(out);
                        let _ = self.render_now();
                        return true;
                    }
                    if row.row.contains(xd, yd) {
                        let path = PathBuf::from(&entry.path);
                        self.pending_drag_start = Some((x_px, y_px));
                        self.pending_drag_file = Some(path.clone());
                        self.pending_click_action = Some(PendingClickAction::OpenFile(path));
                        out.set_capture = true;
                        return true;
                    }
                }
                false
            }
            _ => false,
        }
    }

    fn cycle_audio_output_device(&mut self, out: &mut PendingActions) {
        let devices = dland_providers::volume::win32::list_audio_output_devices();
        if devices.len() < 2 {
            let msg = match self.config.language {
                UiLanguage::Zh => "仅检测到 1 个音频输出设备",
                UiLanguage::En => "Only 1 audio output device available",
            };
            self.show_transient_notice("vol:out:one", "\u{E7F5}", msg, out);
            return;
        }
        let cur_idx = devices.iter().position(|d| d.is_default).unwrap_or(0);
        let next_idx = (cur_idx + 1) % devices.len();
        let next_dev = &devices[next_idx];
        if dland_providers::volume::win32::set_default_audio_output(&next_dev.id) {
            self.audio_devices = dland_providers::volume::win32::list_audio_output_devices();
            if let Some(snap) = dland_providers::volume::win32::sample_master_volume() {
                let _ = self.volume.update_sample(snap, self.config.language);
            }
            self.media.notify_audio_device_changed();
            let msg = match self.config.language {
                UiLanguage::Zh => format!("已切换输出: {}", next_dev.name),
                UiLanguage::En => format!("Output: {}", next_dev.name),
            };
            self.show_transient_notice("vol:out:sw", "\u{E7F5}", &msg, out);
        }
    }

    fn apply_settings_updates(&mut self, out: &mut PendingActions) {
        let updates = self.settings_host.poll_updates();
        if updates.is_empty() {
            // Safety net: if Settings closed unexpectedly while recording, always restore hotkeys.
            if self.hotkeys_suspended && !self.settings_host.is_open() {
                self.hotkeys_suspended = false;
                let _ = self.hotkeys.sync_from_config(self.hwnd, &self.config);
            }
            return;
        }
        let mut pending_hotkey_conflict_check = false;
        for upd in updates {
            let mut config_changed = false;
            let mut hotkeys_changed = false;
            let mut suspend_hotkeys: Option<bool> = None;
            let mut verify_kinds: Vec<HotkeyKind> = Vec::new();
            let mut trigger_shot = false;
            let mut refresh_weather = false;
            for fx in upd.effects {
                match fx {
                    SettingsSideEffect::ConfigChanged => config_changed = true,
                    SettingsSideEffect::HotkeysChanged => hotkeys_changed = true,
                    SettingsSideEffect::SuspendHotkeys(active) => suspend_hotkeys = Some(active),
                    SettingsSideEffect::SetAutoStart(en) => {
                        let _ = autostart::set_enabled(en);
                    }
                    SettingsSideEffect::TriggerScreenshot => trigger_shot = true,
                    SettingsSideEffect::VerifyHotkey(kind) => verify_kinds.push(kind),
                    SettingsSideEffect::RefreshWeather => refresh_weather = true,
                }
            }
            if let Some(active) = suspend_hotkeys {
                self.hotkeys_suspended = active;
                if active {
                    self.hotkeys.unregister_all(self.hwnd);
                } else {
                    let failed = self.hotkeys.sync_from_config(self.hwnd, &self.config);
                    if pending_hotkey_conflict_check && let Some((_, label)) = failed.first() {
                        let msg = match self.config.language {
                            UiLanguage::Zh => format!("热键 {label} 已被其他程序占用，请更换"),
                            UiLanguage::En => format!("Hotkey {label} is held by another app"),
                        };
                        self.show_transient_notice_for(
                            "hk:conflict",
                            "\u{E7BA}",
                            &msg,
                            3_200,
                            self.now_ms(),
                            out,
                        );
                    }
                    pending_hotkey_conflict_check = false;
                }
            }
            if config_changed {
                let scale_changed = self.config.island_scale != upd.config.island_scale
                    || self.config.monitor_target != upd.config.monitor_target
                    || self.config.target_monitor_device_name
                        != upd.config.target_monitor_device_name;
                let lang_changed = self.config.language != upd.config.language;
                let dot_mode_changed = self.config.dot_mode != upd.config.dot_mode;
                let fullscreen_changed =
                    self.config.fullscreen_behavior != upd.config.fullscreen_behavior;
                let agy_changed = self.config.providers.get("agy_quota")
                    != upd.config.providers.get("agy_quota")
                    || self.config.agy_account_aliases != upd.config.agy_account_aliases
                    || self.config.hidden_agy_account_keys != upd.config.hidden_agy_account_keys;
                self.config = upd.config;
                self.save_config();
                if agy_changed {
                    let _ = self.agy.refresh_local_install_if_due(unix_now_secs(), true);
                }
                self.toolbar_ids = self.compute_toolbar_ids();
                if hotkeys_changed {
                    if self.hotkeys_suspended {
                        pending_hotkey_conflict_check = true;
                    } else {
                        let failed = self.hotkeys.sync_from_config(self.hwnd, &self.config);
                        if let Some((_, label)) = failed.first() {
                            let msg = match self.config.language {
                                UiLanguage::Zh => format!("热键 {label} 已被其他程序占用，请更换"),
                                UiLanguage::En => format!("Hotkey {label} is held by another app"),
                            };
                            self.show_transient_notice_for(
                                "hk:conflict",
                                "\u{E7BA}",
                                &msg,
                                3_200,
                                self.now_ms(),
                                out,
                            );
                        }
                    }
                }
                if !self.config.weather_enabled {
                    self.weather.clear();
                    let _ = self.scheduler.clear("weather", self.now_ms());
                }
                let agy_enabled = self
                    .config
                    .is_provider_enabled("agy_quota", self.agy.has_local_install());
                if !agy_enabled {
                    self.agy.clear();
                    let _ = self.scheduler.clear("agy_quota", self.now_ms());
                    let _ = self.scheduler.clear("agy_alert", self.now_ms());
                } else if agy_changed {
                    self.agy.maybe_refresh(&self.config, unix_now_secs(), true);
                }
                if !self.config.media_enabled {
                    let _ = self.scheduler.clear("media", self.now_ms());
                    self.cover_thumb = None;
                    self.cover_key.clear();
                    self.last_media_lyric_pair = (None, None);
                }
                if !self.config.media_enabled || !self.config.pulse_enabled {
                    self.media.set_loopback_active(false);
                }
                if !self.config.is_provider_enabled("volume", true) {
                    let _ = self.scheduler.clear("volume", self.now_ms());
                }
                if !self.config.is_provider_enabled("privacy", true) {
                    let _ = self.scheduler.clear("privacy", self.now_ms());
                }
                if !self.config.is_provider_enabled("network", true) {
                    let _ = self.scheduler.clear("network", self.now_ms());
                }
                if self.config.shelf_enabled
                    && self.shelf.prune_expired(&self.config, unix_now_secs())
                {
                    self.clamp_storage_pagers();
                    self.save_shelf_dpapi();
                }
                self.sync_shelf_expiry_timer(out);
                let panel_disabled = match self.active_panel {
                    ExpandedPanel::Media => !self.config.media_enabled,
                    ExpandedPanel::Screenshots => !self.config.screenshot.enabled,
                    ExpandedPanel::Weather => !self.config.weather_enabled,
                    ExpandedPanel::ShelfClipboard | ExpandedPanel::ShelfFiles => {
                        !self.config.shelf_enabled
                    }
                    ExpandedPanel::Power => !self.config.is_provider_enabled("power", true),
                    ExpandedPanel::AgyQuota => !agy_enabled,
                    _ => false,
                };
                if panel_disabled {
                    self.active_panel = ExpandedPanel::Auto;
                }
                if dot_mode_changed && self.animator.visual_state() != IslandVisualState::Expanded {
                    let rm = self.reduced_motion;
                    if self.config.dot_mode {
                        self.animator.set_visual_state(
                            IslandVisualState::Dot,
                            DOT_WIDTH,
                            false,
                            rm,
                        );
                    } else {
                        let target_w = self.compute_pill_target_width();
                        self.animator.set_visual_state(
                            IslandVisualState::Pill,
                            target_w,
                            false,
                            rm,
                        );
                    }
                }
                if lang_changed {
                    self.refresh_clock(true, out);
                }
                if scale_changed {
                    self.reposition_and_resize(out, true);
                }
                if fullscreen_changed {
                    self.check_fullscreen(out);
                }
                self.sync_scheduler_geometry(false);
                self.sync_poll_timers(out);
                self.notify_visual_change(out);
            }
            if refresh_weather {
                self.weather
                    .maybe_refresh(&self.config, unix_now_secs(), true);
            }
            for kind in verify_kinds {
                if self.hotkeys_suspended {
                    self.hotkeys_suspended = false;
                    let _ = self.hotkeys.sync_from_config(self.hwnd, &self.config);
                }
                let binding = self
                    .config
                    .get_hotkey(kind)
                    .and_then(HotkeyBinding::parse)
                    .unwrap_or_else(|| select_verifiable_hotkey(&self.config).1);
                self.begin_hotkey_verification(kind, binding, out);
            }
            if trigger_shot {
                self.handle_hotkey(HotkeyKind::Screenshot, out);
            }
        }
    }
}

fn unix_now_secs() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_secs() as i64)
}

fn unix_now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_millis() as i64)
}

fn format_mm_ss(ms: i64) -> String {
    let total_secs = (ms.max(0) / 1000) as u64;
    let mins = total_secs / 60;
    let secs = total_secs % 60;
    format!("{mins:02}:{secs:02}")
}

fn scale_rect_px(r: RectF64, scale: f64, pad_px: i32) -> RectI32 {
    let x0 = (r.left * scale).floor() as i32 - pad_px;
    let y0 = (r.top * scale).floor() as i32 - pad_px;
    let x1 = (r.right * scale).ceil() as i32 + pad_px;
    let y1 = (r.bottom * scale).ceil() as i32 + pad_px;
    RectI32::new(x0, y0, (x1 - x0).max(0), (y1 - y0).max(0))
}

pub fn run(
    config: AppConfig,
    config_path: Option<PathBuf>,
    config_read_only: bool,
) -> Result<(), Win32Error> {
    let hinst = unsafe { GetModuleHandleW(None) }
        .map_err(|e| Win32Error::Api(format!("GetModuleHandleW: {e}")))?;
    let class_name = w!("DLAND_ISLAND_WND");

    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        lpfnWndProc: Some(wnd_proc),
        hInstance: hinst.into(),
        hIcon: load_app_icon(hinst.into(), false).unwrap_or_default(),
        hIconSm: load_app_icon(hinst.into(), true).unwrap_or_default(),
        hCursor: unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default(),
        lpszClassName: class_name,
        ..Default::default()
    };
    let atom = unsafe { RegisterClassExW(&wc) };
    if atom == 0 {
        return Err(Win32Error::Api("RegisterClassExW failed".into()));
    }

    let flyin_wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        lpfnWndProc: Some(flyin_wnd_proc),
        hInstance: hinst.into(),
        hCursor: unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default(),
        lpszClassName: w!("DLAND_FLYIN_WND"),
        ..Default::default()
    };
    let _ = unsafe { RegisterClassExW(&flyin_wc) };

    let monitors = enumerate_monitors();
    let monitor = select_target_monitor(
        &monitors,
        config.monitor_target,
        config.target_monitor_device_name.as_deref(),
        get_cursor_pos(),
    )
    .cloned()
    .unwrap_or(dland_core::centering::MonitorDescriptor {
        device_name: "PRIMARY".into(),
        monitor_rect: RectI32::new(0, 0, 1920, 1080),
        work_rect: RectI32::new(0, 0, 1920, 1040),
        dpi_x: 96,
        dpi_y: 96,
        is_primary: true,
    });

    let init_rect = calculate_island_window_rect(
        &monitor,
        WINDOW_WIDTH_BASE,
        dland_core::island_state::WINDOW_HEIGHT_IDLE,
        config.island_scale,
    );

    let hwnd = unsafe {
        CreateWindowExW(
            WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            class_name,
            w!("DLAND"),
            WS_POPUP,
            init_rect.x,
            init_rect.y,
            init_rect.width,
            init_rect.height,
            None,
            None,
            Some(hinst.into()),
            None,
        )
    }
    .map_err(|e| Win32Error::Api(format!("CreateWindowExW: {e}")))?;

    let dpi = monitor.dpi_x.max(48);
    let init_eff_dpi = ((dpi as f64) * config.island_scale.factor()).max(48.0) as f32;
    let renderer = match DCompRenderer::new(
        hwnd,
        init_rect.width.max(1) as u32,
        init_rect.height.max(1) as u32,
        init_eff_dpi,
    ) {
        Ok(r) => r,
        Err(e) => {
            unsafe {
                let _ = DestroyWindow(hwnd);
            }
            return Err(Win32Error::Api(format!("DCompRenderer::new: {e}")));
        }
    };

    let mut clock = ClockProvider::new();
    let initial_snap = sample_local_clock(config.language);
    let rolling_clock = RollingClockState::new(&initial_snap.hm);
    clock.set_snapshot(initial_snap);
    clock.start();

    let mut scheduler = ActivityScheduler::new();
    if let Some(act) = clock.peek() {
        let _ = scheduler.upsert("clock", act, 0);
    }

    let init_state = if config.dot_mode {
        IslandVisualState::Dot
    } else {
        IslandVisualState::Pill
    };
    let init_w = if init_state == IslandVisualState::Dot {
        DOT_WIDTH
    } else {
        scheduler
            .peek_main()
            .map(|m| renderer.measure_pill_width(m, clock.snapshot().map(|s| s.hm.as_str())))
            .unwrap_or(PILL_MIN_WIDTH)
    };
    let animator = IslandAnimator::new(init_state, init_w);

    let mut hotkeys = HotkeyManager::new();
    let _ = hotkeys.sync_from_config(hwnd, &config);

    let tray = TrayIconHost::new(hwnd, "DLAND").ok();
    let drop_target = Some(DropTargetHost::register(hwnd));
    let fg_hook = ForegroundEventHook::install(hwnd, WM_FOREGROUND_CHANGED);
    let activate_msg = activate_message_id();
    let taskbar_created_msg = taskbar_created_message_id();
    let reduced_motion = is_reduced_motion_enabled();

    let shelf_path = clipboard::win32::default_shelf_path();
    let mut shelf =
        clipboard::win32::load_store_dpapi(&shelf_path).unwrap_or_else(|_| ShelfStore::new());
    shelf.prune_expired(&config, unix_now_secs());

    let mut media = MediaProvider::new();
    media.start();

    let mut power = PowerProvider::new();
    if config.is_provider_enabled("power", true)
        && let Some(snap) = dland_providers::power::win32::sample_power_status()
    {
        let _ = power.update_sample(snap, config.language);
    }
    let volume = VolumeProvider::new();
    let audio_devices = Vec::new();
    let privacy = PrivacyProvider::new();
    let network = NetworkProvider::new();
    let mut side_alerts = SideAlertsProvider::new();
    if config.is_provider_enabled("side_alerts", true) {
        let _ = side_alerts.update_sample(
            dland_providers::side_alerts::win32::sample_lock_keys(),
            config.language,
        );
    }

    let mut agy = AgyMonitorProvider::new();
    agy.start();
    if config.is_provider_enabled("agy_quota", agy.has_local_install()) {
        agy.maybe_refresh(&config, unix_now_secs(), true);
    }

    let mut app_state = IslandAppState {
        hwnd,
        config,
        config_path,
        config_read_only,
        scheduler,
        clock,
        rolling_clock,
        animator,
        contrast: ContrastHysteresisState::new(DEFAULT_DEBOUNCE_SAMPLES, false),
        backdrop: Some(AsyncBackdropSampler::start(hwnd, WM_BACKDROP_LUMINANCE)),
        renderer,
        hotkeys,
        hotkeys_suspended: false,
        tray,
        drop_target,
        _fg_hook: fg_hook,
        volume_watcher: Some(VolumeWatcher::start(hwnd, WM_PROVIDER_VOLUME)),
        privacy_watcher: PrivacyWatcher::start(hwnd, WM_PROVIDER_PRIVACY),
        network_watcher: NetworkWatcher::start(hwnd, WM_PROVIDER_NETWORK),
        start_instant: Instant::now(),
        last_frame: Instant::now(),
        reduced_motion,
        clock_timer_active: false,
        contrast_timer_active: false,
        contrast_fast_mode: false,
        follow_cursor_timer_active: false,
        shelf_expiry_deadline_secs: None,
        tracking_mouse_leave: false,
        leave_grace_active: false,
        is_hidden: false,
        is_yielding_fullscreen: false,
        expanded_by_hover: false,
        pre_drop_state: None,
        hovered_toolbar_idx: None,
        active_monitor_device: monitor.device_name,
        active_monitor_rect: monitor.monitor_rect,
        window_rect_px: init_rect,
        last_effective_dpi: init_eff_dpi,
        last_region_shapes: Vec::new(),
        dpi,
        toolbar_ids: Vec::new(),
        is_capturing: false,
        screenshot_rev: 0,
        screenshot_thumb: None,
        screenshot_drag_file: None,
        gallery_thumbs: HashMap::new(),
        pending_drag_start: None,
        pending_drag_file: None,
        pending_click_action: None,
        active_fly_in: None,
        pins: PinManager::new(),
        countdown_remaining_s: None,
        countdown_total_s: 3,
        media,
        cover_rev: 0,
        cover_key: String::new(),
        cover_thumb: None,
        shelf,
        shelf_path,
        power,
        volume,
        audio_devices,
        privacy,
        usb: UsbProvider::new(),
        network,
        side_alerts,
        weather: WeatherProvider::new(),
        agy,
        settings_host: SettingsWindowHost::new(),
        active_panel: ExpandedPanel::Auto,
        last_expanded_panel: ExpandedPanel::Clock,
        storage_pagers: StoragePanelPagers::new(),
        spectrum_timer_active: false,
        m4_poll_tick: 0,
        last_media_lyric_pair: (None, None),
    };
    app_state.toolbar_ids = app_state.compute_toolbar_ids();

    let mut init_actions = PendingActions::default();
    app_state.queue_region_if_changed(&mut init_actions);
    app_state.sync_poll_timers(&mut init_actions);
    app_state.sync_shelf_expiry_timer(&mut init_actions);
    let _ = app_state.render_now();

    let host = Box::new(IslandHost {
        hwnd,
        activate_msg,
        taskbar_created_msg,
        state: RefCell::new(app_state),
    });

    unsafe {
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, (&*host as *const IslandHost) as isize);
    }
    let _ = clipboard::win32::register_clipboard_listener(hwnd);
    init_actions.show_window = Some(true);
    host.execute_actions(init_actions);

    let mut msg = MSG::default();
    'main_loop: loop {
        let (animating, _) = host.is_animating_and_visible();
        if animating {
            while unsafe { PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE) }.as_bool() {
                if msg.message == WM_QUIT {
                    break 'main_loop;
                }
                unsafe {
                    let _ = TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
            }
            // Re-query after draining messages so a DeviceLost rebuild never leaves a closed HANDLE.
            let (still_animating, handle_opt) = host.is_animating_and_visible();
            if !still_animating {
                continue;
            }
            let wait_res = if let Some(h) = handle_opt {
                let handles = [h];
                unsafe {
                    MsgWaitForMultipleObjectsEx(
                        Some(&handles),
                        FRAME_WAIT_FALLBACK_MS,
                        QS_ALLINPUT,
                        MWMO_INPUTAVAILABLE,
                    )
                }
            } else {
                unsafe { MsgWaitForMultipleObjectsEx(None, 16, QS_ALLINPUT, MWMO_INPUTAVAILABLE) }
            };
            if wait_res == WAIT_OBJECT_0 || wait_res == WAIT_TIMEOUT {
                host.tick_animation_frame();
            }
        } else {
            let ret = unsafe { GetMessageW(&mut msg, None, 0, 0) };
            if ret.0 <= 0 {
                break 'main_loop;
            }
            unsafe {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }

    {
        if let Ok(mut st_guard) = host.state.try_borrow_mut() {
            let st = &mut *st_guard;
            st.stop_background_workers();
            st.settings_host.close();
            st.agy.stop();
            st.media.stop();
            let exit_policy_changed = st.shelf.apply_exit_policy(&st.config);
            if st.config.shelf_enabled || exit_policy_changed {
                st.save_shelf_dpapi();
            }
            st.pins.close_all();
            let _ = st.tray.take();
        }
    }
    let _ = host;
    Ok(())
}

unsafe extern "system" fn wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *const IslandHost;
    if ptr.is_null() {
        return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
    }
    let host = unsafe { &*ptr };

    if host.activate_msg != 0 && msg == host.activate_msg {
        let actions = {
            if let Ok(mut st) = host.state.try_borrow_mut() {
                if st.is_capturing {
                    None
                } else {
                    let mut out = PendingActions::default();
                    st.is_hidden = false;
                    st.expanded_by_hover = false;
                    st.wake_from_dot_if_needed();
                    let target_w = st.compute_pill_target_width();
                    let rm = st.reduced_motion;
                    st.animator
                        .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
                    st.update_visibility(&mut out);
                    st.notify_visual_change(&mut out);
                    Some(out)
                }
            } else {
                None
            }
        };
        if let Some(a) = actions {
            host.execute_actions(a);
        }
        return LRESULT(0);
    }

    if host.taskbar_created_msg != 0 && msg == host.taskbar_created_msg {
        if let Ok(st) = host.state.try_borrow()
            && let Some(tray) = &st.tray
        {
            let _ = tray.re_add();
        }
        return LRESULT(0);
    }

    match msg {
        WM_NCHITTEST => {
            let x = (lparam.0 & 0xFFFF) as i16 as i32;
            let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
            let hit = if let Ok(st) = host.state.try_borrow() {
                if st.is_capturing {
                    IslandHitRegion::Outside
                } else {
                    let (xd, yd) = st.screen_to_dip(x, y);
                    st.animator.hit_test(xd, yd, st.toolbar_ids.len())
                }
            } else {
                IslandHitRegion::Outside
            };
            match hit {
                IslandHitRegion::Outside => LRESULT(HTTRANSPARENT as isize),
                _ => LRESULT(HTCLIENT as isize),
            }
        }
        WM_MOUSEMOVE => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    if st.leave_grace_active {
                        out.timers_to_kill.push(TIMER_LEAVE_GRACE);
                        st.leave_grace_active = false;
                    }
                    if !st.tracking_mouse_leave {
                        let mut tme = TRACKMOUSEEVENT {
                            cbSize: std::mem::size_of::<TRACKMOUSEEVENT>() as u32,
                            dwFlags: TME_LEAVE,
                            hwndTrack: hwnd,
                            dwHoverTime: 0,
                        };
                        if unsafe { TrackMouseEvent(&mut tme) }.is_ok() {
                            st.tracking_mouse_leave = true;
                        }
                    }
                    let x = (lparam.0 & 0xFFFF) as i16 as i32;
                    let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;

                    if let Some((sx0, sy0)) = st.pending_drag_start {
                        if (wparam.0 & (MK_LBUTTON.0 as usize)) == 0 {
                            st.pending_drag_start = None;
                            st.pending_drag_file = None;
                            st.pending_click_action = None;
                            out.release_capture = true;
                        } else if (x - sx0).abs() >= 4 || (y - sy0).abs() >= 4 {
                            st.pending_drag_start = None;
                            st.pending_click_action = None;
                            out.release_capture = true;
                            if let Some(path) = st.pending_drag_file.take() {
                                out.start_drag_file = Some(path);
                            }
                        }
                    }

                    let (xd, yd) = st.client_to_dip(x, y);
                    let hit = st.animator.hit_test(xd, yd, st.toolbar_ids.len());
                    let new_tb_hover = match hit {
                        IslandHitRegion::ToolbarButton(i) => Some(i),
                        _ => None,
                    };
                    let tb_changed = new_tb_hover != st.hovered_toolbar_idx;
                    st.hovered_toolbar_idx = new_tb_hover;

                    if !st.animator.is_hovering() {
                        let rm = st.reduced_motion;
                        st.animator.set_hovering(true, rm);
                        if st.config.hover_auto_expand
                            && st.animator.visual_state() == IslandVisualState::Pill
                        {
                            st.expanded_by_hover = true;
                            if st.resolve_expanded_panel() == ExpandedPanel::Screenshots {
                                st.ensure_gallery_thumbs_loaded();
                            }
                            st.animator.set_visual_state(
                                IslandVisualState::Expanded,
                                EXPANDED_DEFAULT_WIDTH_DIP,
                                false,
                                rm,
                            );
                        }
                        st.notify_visual_change(&mut out);
                    } else if tb_changed {
                        let _ = st.render_now();
                    }
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_MOUSELEAVE => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    st.tracking_mouse_leave = false;
                    // Keep `pending_drag_start` alive while mouse capture is active so
                    // dragging downward off the narrow pill still triggers OLE drag-out.
                    let mut out = PendingActions::default();
                    if !st.leave_grace_active {
                        st.leave_grace_active = true;
                        out.timers_to_set.push((TIMER_LEAVE_GRACE, LEAVE_GRACE_MS));
                    }
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_CAPTURECHANGED | WM_CANCELMODE => {
            if let Ok(mut st) = host.state.try_borrow_mut() {
                st.pending_drag_start = None;
                st.pending_drag_file = None;
                st.pending_click_action = None;
            }
            LRESULT(0)
        }
        WM_LBUTTONDOWN => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    let rm = st.reduced_motion;
                    let x = (lparam.0 & 0xFFFF) as i16 as i32;
                    let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                    let (xd, yd) = st.client_to_dip(x, y);
                    match st.animator.hit_test(xd, yd, st.toolbar_ids.len()) {
                        IslandHitRegion::ToolbarButton(idx) => {
                            if let Some(id) = st.toolbar_ids.get(idx).cloned() {
                                match id.as_str() {
                                    // Right-click menu "截图" opens the Screenshot Storage Gallery
                                    // (NOT triggering a new screenshot capture).
                                    "screenshot" => st
                                        .open_or_toggle_panel(ExpandedPanel::Screenshots, &mut out),
                                    "clock" => {
                                        st.open_or_toggle_panel(ExpandedPanel::Clock, &mut out)
                                    }
                                    "media" => {
                                        st.open_or_toggle_panel(ExpandedPanel::Media, &mut out)
                                    }
                                    "weather" => {
                                        st.open_or_toggle_panel(ExpandedPanel::Weather, &mut out)
                                    }
                                    "power" => {
                                        st.open_or_toggle_panel(ExpandedPanel::Power, &mut out)
                                    }
                                    "agy_quota" => {
                                        st.open_or_toggle_panel(ExpandedPanel::AgyQuota, &mut out)
                                    }
                                    "shelf:clipboard" => st.open_or_toggle_panel(
                                        ExpandedPanel::ShelfClipboard,
                                        &mut out,
                                    ),
                                    "shelf:files" => {
                                        st.open_or_toggle_panel(ExpandedPanel::ShelfFiles, &mut out)
                                    }
                                    _ => {}
                                }
                            }
                        }
                        IslandHitRegion::DotSensor => {
                            st.wake_from_dot_if_needed();
                            st.expanded_by_hover = false;
                            let target_w = st.compute_pill_target_width();
                            st.animator.set_visual_state(
                                IslandVisualState::Pill,
                                target_w,
                                false,
                                rm,
                            );
                            st.notify_visual_change(&mut out);
                        }
                        IslandHitRegion::Body | IslandHitRegion::SplitCircle => {
                            if st.handle_expanded_body_click(x, y, xd, yd, &mut out) {
                                // Consumed by media transport / screenshot gallery / shelf row controls.
                            } else {
                                let draggable_shot = st
                                    .scheduler
                                    .peek_main()
                                    .is_some_and(|m| m.provider_id == "screenshot")
                                    && st.active_panel == ExpandedPanel::Auto
                                    && st.screenshot_drag_file.is_some();
                                if draggable_shot {
                                    st.pending_drag_start = Some((x, y));
                                    st.pending_drag_file = st.screenshot_drag_file.clone();
                                    st.pending_click_action =
                                        Some(PendingClickAction::ToggleExpand);
                                    out.set_capture = true;
                                } else {
                                    let next = match st.animator.visual_state() {
                                        IslandVisualState::Expanded => IslandVisualState::Pill,
                                        _ => IslandVisualState::Expanded,
                                    };
                                    st.expanded_by_hover = false;
                                    st.wake_from_dot_if_needed();
                                    if next == IslandVisualState::Expanded
                                        && st.resolve_expanded_panel() == ExpandedPanel::Screenshots
                                    {
                                        st.ensure_gallery_thumbs_loaded();
                                    }
                                    let target_w = if next == IslandVisualState::Expanded {
                                        EXPANDED_DEFAULT_WIDTH_DIP
                                    } else {
                                        st.compute_pill_target_width()
                                    };
                                    st.animator.set_visual_state(next, target_w, false, rm);
                                    st.notify_visual_change(&mut out);
                                }
                            }
                        }
                        IslandHitRegion::HoverBridge | IslandHitRegion::Outside => {}
                    }
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_LBUTTONUP => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    if st.pending_drag_start.take().is_some() {
                        st.pending_drag_file = None;
                        out.release_capture = true;
                        match st.pending_click_action.take() {
                            Some(PendingClickAction::CopyScreenshot(path)) => {
                                st.copy_stored_screenshot_to_clipboard(&path, &mut out);
                            }
                            Some(PendingClickAction::OpenFile(path)) => {
                                let _ =
                                    clipboard::win32::open_file_in_shell(&path.to_string_lossy());
                            }
                            Some(PendingClickAction::ToggleExpand) | None => {
                                let rm = st.reduced_motion;
                                let next = match st.animator.visual_state() {
                                    IslandVisualState::Expanded => IslandVisualState::Pill,
                                    _ => IslandVisualState::Expanded,
                                };
                                st.expanded_by_hover = false;
                                st.wake_from_dot_if_needed();
                                let target_w = if next == IslandVisualState::Expanded {
                                    EXPANDED_DEFAULT_WIDTH_DIP
                                } else {
                                    st.compute_pill_target_width()
                                };
                                st.animator.set_visual_state(next, target_w, false, rm);
                                st.notify_visual_change(&mut out);
                            }
                        }
                    }
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_RBUTTONUP => {
            let x = (lparam.0 & 0xFFFF) as i16 as i32;
            let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let (xd, yd) = st.client_to_dip(x, y);
                    if st.handle_expanded_right_click(xd, yd) {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        let next_open = !st.animator.is_toolbar_open();
                        let rm = st.reduced_motion;
                        st.toolbar_ids = st.compute_toolbar_ids();
                        st.animator.set_toolbar_open(next_open, rm);
                        st.reposition_and_resize(&mut out, false);
                        st.notify_visual_change(&mut out);
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_MOUSEWHEEL | WM_MOUSEHWHEEL => {
            let delta = ((wparam.0 >> 16) & 0xFFFF) as u16 as i16;
            let x_screen = (lparam.0 & 0xFFFF) as u16 as i16 as i32;
            let y_screen = ((lparam.0 >> 16) & 0xFFFF) as u16 as i16 as i32;
            let axis = if msg == WM_MOUSEHWHEEL {
                WheelAxis::Horizontal
            } else {
                WheelAxis::Vertical
            };
            let (handled, actions) = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing {
                        (msg == WM_MOUSEWHEEL, None)
                    } else {
                        let cursor_dip = st.screen_to_dip(x_screen, y_screen);
                        let mut out = PendingActions::default();
                        let handled = st.on_mouse_wheel(delta, axis, cursor_dip, &mut out);
                        (handled, Some(out))
                    }
                } else {
                    (msg == WM_MOUSEWHEEL, None)
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            if handled {
                LRESULT(0)
            } else {
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
        }
        WM_CLIPBOARDUPDATE => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.on_clipboard_update(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_DEVICECHANGE => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.on_device_change(wparam.0, lparam.0, &mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_SETTINGS_EVENT => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.apply_settings_updates(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_PROVIDER_VOLUME => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.on_volume_watch_event(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_PROVIDER_PRIVACY => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.on_privacy_watch_event(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_PROVIDER_NETWORK => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.on_network_watch_event(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_BACKDROP_LUMINANCE => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        st.on_backdrop_luminance(&mut out);
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_TIMER => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        let rm = st.reduced_motion;
                        match wparam.0 {
                            TIMER_CLOCK => {
                                st.refresh_clock(false, &mut out);
                                st.poll_m4_providers(&mut out);
                            }
                            TIMER_SPECTRUM => st.poll_media_spectrum_tick(&mut out),
                            TIMER_CONTRAST => st.sample_contrast(&mut out),
                            TIMER_SHELF_EXPIRY => st.on_shelf_expiry_timer(&mut out),
                            TIMER_LEAVE_GRACE => {
                                out.timers_to_kill.push(TIMER_LEAVE_GRACE);
                                st.leave_grace_active = false;
                                let still_inside = get_cursor_pos().is_some_and(|(sx, sy)| {
                                    let (xd, yd) = st.screen_to_dip(sx, sy);
                                    st.animator.hit_test(xd, yd, st.toolbar_ids.len())
                                        != IslandHitRegion::Outside
                                });
                                if !still_inside {
                                    st.hovered_toolbar_idx = None;
                                    st.animator.set_hovering(false, rm);
                                    if st.animator.is_toolbar_open() {
                                        st.animator.set_toolbar_open(false, rm);
                                    }
                                    if st.expanded_by_hover
                                        && st.animator.visual_state() == IslandVisualState::Expanded
                                    {
                                        st.expanded_by_hover = false;
                                        let target_w = st.compute_pill_target_width();
                                        st.animator.set_visual_state(
                                            IslandVisualState::Pill,
                                            target_w,
                                            false,
                                            rm,
                                        );
                                    }
                                    st.notify_visual_change(&mut out);
                                }
                            }
                            TIMER_EXPIRY => {
                                let now_ms = st.now_ms();
                                if let Some(next_set) = st.scheduler.expire_due(now_ms) {
                                    st.animator.set_split_active(next_set.is_split(), rm);
                                    if st.config.dot_mode
                                        && !next_set.is_split()
                                        && next_set.main().is_some_and(|m| m.provider_id == "clock")
                                        && st.animator.visual_state() == IslandVisualState::Pill
                                    {
                                        st.animator.set_visual_state(
                                            IslandVisualState::Dot,
                                            DOT_WIDTH,
                                            false,
                                            rm,
                                        );
                                    } else if st.animator.visual_state() == IslandVisualState::Pill
                                    {
                                        let target_w = st.compute_pill_target_width();
                                        st.animator.set_visual_state(
                                            IslandVisualState::Pill,
                                            target_w,
                                            false,
                                            rm,
                                        );
                                    }
                                    st.notify_visual_change(&mut out);
                                }
                                if let Some(_rolled_back) =
                                    st.hotkeys.poll_verification_timeout(hwnd, now_ms)
                                {
                                    let msg = match st.config.language {
                                        UiLanguage::Zh => "快捷键验证超时，已回滚",
                                        UiLanguage::En => "Hotkey verify timed out; restored",
                                    };
                                    st.show_transient_notice(
                                        "hk:timeout",
                                        "\u{E7BA}",
                                        msg,
                                        &mut out,
                                    );
                                }
                                st.sync_expiry_timer(&mut out);
                            }
                            TIMER_FOLLOW_CURSOR => {
                                let monitors = enumerate_monitors();
                                if let Some(target) = select_target_monitor(
                                    &monitors,
                                    st.config.monitor_target,
                                    st.config.target_monitor_device_name.as_deref(),
                                    get_cursor_pos(),
                                ) && target.device_name != st.active_monitor_device
                                {
                                    st.reposition_and_resize(&mut out, true);
                                }
                            }
                            TIMER_SHOT_COUNTDOWN => {
                                if let Some(rem) = st.countdown_remaining_s {
                                    if rem <= 1 {
                                        st.cancel_countdown(false, &mut out);
                                        out.launch_screenshot = true;
                                    } else {
                                        let next_rem = rem - 1;
                                        st.countdown_remaining_s = Some(next_rem);
                                        st.update_countdown_activity(next_rem, &mut out);
                                    }
                                } else {
                                    out.timers_to_kill.push(TIMER_SHOT_COUNTDOWN);
                                }
                            }
                            _ => {}
                        }
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_FOREGROUND_CHANGED => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.check_fullscreen(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_SETTINGCHANGE => {
            if let Ok(mut st) = host.state.try_borrow_mut() {
                st.reduced_motion = is_reduced_motion_enabled();
            }
            LRESULT(0)
        }
        WM_DISPLAYCHANGE | WM_DPICHANGED => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        st.reposition_and_resize(&mut out, true);
                        let _ = st.render_now();
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_HOTKEY => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        match st.hotkeys.on_wm_hotkey(wparam.0 as i32) {
                            Some(HotkeyDispatch::Verified(kind, binding)) => {
                                if st.config.get_hotkey(kind) != Some(binding.label.as_str()) {
                                    st.config.set_hotkey(kind, Some(binding.label.clone()));
                                    st.save_config();
                                }
                                let msg = match st.config.language {
                                    UiLanguage::Zh => {
                                        format!("快捷键 {} 已验证生效", binding.label)
                                    }
                                    UiLanguage::En => format!("Hotkey {} verified", binding.label),
                                };
                                st.show_transient_notice("hk:verified", "\u{E73E}", &msg, &mut out);
                            }
                            Some(HotkeyDispatch::Trigger(kind)) => {
                                st.handle_hotkey(kind, &mut out);
                            }
                            None => {}
                        }
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_TRAYICON => {
            let ev = (lparam.0 & 0xFFFF) as u32;
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        if ev == WM_RBUTTONUP {
                            let pin_count = st.pins.active_count();
                            out.open_tray_menu = Some((st.config.clone(), st.is_hidden, pin_count));
                        } else if ev == WM_LBUTTONDBLCLK {
                            st.handle_hotkey(HotkeyKind::Settings, &mut out);
                        } else if ev == WM_LBUTTONDOWN {
                            st.is_hidden = false;
                            st.update_visibility(&mut out);
                        }
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_ISLAND_DRAG_ENTER => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.is_capturing || !st.config.shelf_enabled {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        let rm = st.reduced_motion;
                        if st.pre_drop_state.is_none() {
                            st.pre_drop_state = Some(st.animator.visual_state());
                        }
                        st.animator.set_drop_hover(true, rm);
                        if st.animator.visual_state() != IslandVisualState::Expanded {
                            st.animator.set_visual_state(
                                IslandVisualState::Expanded,
                                EXPANDED_DEFAULT_WIDTH_DIP,
                                false,
                                rm,
                            );
                        }
                        st.notify_visual_change(&mut out);
                        Some(out)
                    }
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_ISLAND_DRAG_LEAVE => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    let rm = st.reduced_motion;
                    st.animator.set_drop_hover(false, rm);
                    if let Some(prev) = st.pre_drop_state.take()
                        && prev != IslandVisualState::Expanded
                        && st.animator.visual_state() == IslandVisualState::Expanded
                    {
                        let target_w = if prev == IslandVisualState::Dot {
                            DOT_WIDTH
                        } else {
                            st.compute_pill_target_width()
                        };
                        st.animator.set_visual_state(prev, target_w, false, rm);
                    }
                    st.notify_visual_change(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_ISLAND_FILES_DROPPED => {
            let actions = {
                if let Ok(mut st_guard) = host.state.try_borrow_mut() {
                    let st = &mut *st_guard;
                    let mut out = PendingActions::default();
                    let rm = st.reduced_motion;
                    st.animator.set_drop_hover(false, rm);
                    st.pre_drop_state = None;
                    let dropped = st
                        .drop_target
                        .as_ref()
                        .map(DropTargetHost::take_dropped_paths)
                        .unwrap_or_default();
                    if st.config.shelf_enabled && !dropped.is_empty() {
                        let now_secs = unix_now_secs();
                        let added = st.shelf.push_files(&dropped, now_secs);
                        if added > 0 {
                            st.shelf.prune_expired(&st.config, now_secs);
                            st.storage_pagers.reset_panel(StoragePanelKind::Files);
                            st.save_shelf_dpapi();
                            st.sync_shelf_expiry_timer(&mut out);
                            st.active_panel = ExpandedPanel::ShelfFiles;
                            st.expanded_by_hover = false;
                            st.wake_from_dot_if_needed();
                            st.animator.set_visual_state(
                                IslandVisualState::Expanded,
                                EXPANDED_DEFAULT_WIDTH_DIP,
                                false,
                                rm,
                            );
                            st.animator
                                .trigger_absorption(Rgba::rgb(0x10, 0xE8, 0x8A), rm);
                        }
                    }
                    st.notify_visual_change(&mut out);
                    Some(out)
                } else {
                    None
                }
            };
            if let Some(a) = actions {
                host.execute_actions(a);
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            for id in [
                TIMER_CLOCK,
                TIMER_CONTRAST,
                TIMER_FOLLOW_CURSOR,
                TIMER_LEAVE_GRACE,
                TIMER_EXPIRY,
                TIMER_SHOT_COUNTDOWN,
                TIMER_SPECTRUM,
                TIMER_SHELF_EXPIRY,
            ] {
                let _ = unsafe { KillTimer(Some(hwnd), id) };
            }
            clipboard::win32::unregister_clipboard_listener(hwnd);
            if let Ok(mut st) = host.state.try_borrow_mut() {
                st.stop_background_workers();
                st.active_fly_in = None;
                if let Some(mut dt) = st.drop_target.take() {
                    dt.revoke();
                }
                st.hotkeys.unregister_all(hwnd);
            }
            unsafe {
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
                PostQuitMessage(0);
            }
            LRESULT(0)
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
    }
}

unsafe extern "system" fn flyin_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
}
