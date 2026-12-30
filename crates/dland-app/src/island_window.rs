//! Native Win32 + DirectComposition Dynamic Island window and event loop (M1.5).

use std::cell::RefCell;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;

use dland_capture::beautify::BeautifyPreset;
use dland_capture::export::win32::{
    copy_image_to_clipboard, read_image_from_clipboard, start_file_drag_out,
};
use dland_capture::overlay::{capture_repeat_last_region, run_screenshot_session};
use dland_capture::pin::win32::PinManager;
use dland_capture::{CaptureResult, ScreenshotOutcome};
use dland_core::activity::ActivitySet;
use dland_core::annotation::{RectI32, Rgba};
use dland_core::centering::{calculate_island_window_rect, select_target_monitor};
use dland_core::config::{AppConfig, MonitorTargetMode, SurfaceThemeMode, UiLanguage};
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
use dland_core::storage_pager::{StoragePanelKind, WheelAxis, should_route_wheel_to_storage_panel};
use dland_providers::IslandProvider;
use dland_providers::agy_monitor::AgyMonitorProvider;
use dland_providers::clipboard::{self, ShelfStore};
use dland_providers::clock::{ClockProvider, sample_local_clock};
use dland_providers::media::{MediaPlaybackState, MediaProvider};
use dland_providers::power::PowerProvider;
use dland_providers::privacy::PrivacySnapshotSlot;
use dland_providers::privacy::win32::PrivacyWatcher;
use dland_providers::side_alerts::SideAlertsProvider;
use dland_render::dcomp_backend::DCompRenderer;
use dland_render::fly_in_overlay::FlyInOverlaySurface;
use dland_render::{
    ExpandedClockView, IslandFrameState, PrivacyDotsView, RenderBackend, RenderError,
    SCREENSHOT_GALLERY_VISIBLE_CARDS, SHELF_VISIBLE_ROWS, ThemePalette, ThumbnailPreview,
    ToolbarButtonState, ToolbarRenderState, compute_screenshot_gallery_layout,
    compute_shelf_panel_layout,
};
use dland_settings::webview2_host::{SettingsWindowHost, WM_SETTINGS_EVENT};
use dland_win32::Win32Error;
use dland_win32::autostart;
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
    HWND, LPARAM, LRESULT, POINT, RECT, WAIT_OBJECT_0, WAIT_TIMEOUT, WPARAM,
};
use windows::Win32::Graphics::Gdi::ScreenToClient;
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::SystemServices::MK_LBUTTON;
use windows::Win32::UI::Input::KeyboardAndMouse::{
    ReleaseCapture, SetCapture, TME_LEAVE, TRACKMOUSEEVENT, TrackMouseEvent,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GWLP_USERDATA, GetMessageW,
    GetWindowLongPtrW, GetWindowRect, HTCLIENT, HTTRANSPARENT, HWND_TOPMOST, IDC_ARROW, KillTimer,
    LoadCursorW, MSG, MWMO_INPUTAVAILABLE, MsgWaitForMultipleObjectsEx, PM_REMOVE, PeekMessageW,
    PostMessageW, PostQuitMessage, QS_ALLINPUT, RegisterClassExW, SW_HIDE, SW_SHOWNOACTIVATE,
    SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SetTimer, SetWindowLongPtrW, SetWindowPos, ShowWindow,
    TranslateMessage, WM_APP, WM_CANCELMODE, WM_CAPTURECHANGED, WM_DESTROY, WM_DISPLAYCHANGE,
    WM_DPICHANGED, WM_HOTKEY, WM_LBUTTONDBLCLK, WM_LBUTTONDOWN, WM_LBUTTONUP, WM_MOUSEMOVE,
    WM_NCHITTEST, WM_QUIT, WM_RBUTTONUP, WM_SETTINGCHANGE, WM_TIMER, WNDCLASSEXW, WS_EX_NOACTIVATE,
    WS_EX_NOREDIRECTIONBITMAP, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT, WS_POPUP,
};
use windows::core::w;

use crate::drop_target::{
    DropTargetHost, WM_ISLAND_DRAG_ENTER, WM_ISLAND_DRAG_LEAVE, WM_ISLAND_FILES_DROPPED,
};
use crate::io_worker::win32::IoWorker;
use crate::io_worker::{
    CopyRequestTracker, CopyScreenshotOutcome, CopyScreenshotRequest, FileMetadataRequest,
    IoCompletion, PendingPngCache, PngWriteRequest, ThumbDecodeTracker,
};
use crate::island_controller::{
    EXPANDED_DEFAULT_WIDTH_DIP, ExpandedPanel, IslandController, PendingActions,
    PendingClickAction, TIMER_SHOT_COUNTDOWN,
};
use crate::poll_worker::win32::BackgroundWorker;
use crate::poll_worker::{
    BackdropRequest, PollTimerInputs, PollTimerPlan, ProviderPollRequest,
    compute_shelf_expiry_wait_ms,
};

pub const ISLAND_WINDOW_CLASS: &str = "DLAND_ISLAND_WND";

const WM_MOUSELEAVE: u32 = 0x02A3;
const WM_MOUSEWHEEL: u32 = 0x020A;
const WM_MOUSEHWHEEL: u32 = 0x020E;
const WM_DEVICECHANGE: u32 = 0x0219;
const WM_CLIPBOARDUPDATE: u32 = 0x031D;
const WM_FOREGROUND_CHANGED: u32 = WM_APP + 102;
const WM_WORKER_PROVIDERS: u32 = WM_APP + 103;
const WM_WORKER_BACKDROP: u32 = WM_APP + 104;
const WM_WORKER_IO: u32 = WM_APP + 105;
const WM_WORKER_PRIVACY: u32 = WM_APP + 106;

const TIMER_CLOCK: usize = 2;
const TIMER_CONTRAST: usize = 3;
const TIMER_FOLLOW_CURSOR: usize = 5;
const TIMER_LEAVE_GRACE: usize = 6;
const TIMER_EXPIRY: usize = 7;
const TIMER_SPECTRUM: usize = 9;
const TIMER_SHELF_EXPIRY: usize = 10;

const CLOCK_INTERVAL_MS: u32 = 1_000;
const FOLLOW_CURSOR_INTERVAL_MS: u32 = 300;
const LEAVE_GRACE_MS: u32 = 150;
const SPECTRUM_INTERVAL_MS: u32 = 40;
const FRAME_WAIT_FALLBACK_MS: u32 = 8;
const REGION_AA_PAD_PX: i32 = 3;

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

struct IslandHost {
    hwnd: HWND,
    activate_msg: u32,
    taskbar_created_msg: u32,
    state: RefCell<IslandAppState>,
}

impl IslandHost {
    fn execute_actions(&self, mut actions: PendingActions) {
        if let Some(en) = actions.set_autostart.take() {
            let _ = autostart::set_enabled(en);
        }

        // Phase 1: execute deferred state-bound intents against IslandAppState in a single borrow.
        let has_state_intents = actions.save_config
            || actions.save_shelf
            || actions.set_media_loopback_active.is_some()
            || !actions.media_commands.is_empty()
            || actions.provider_poll_request.is_some()
            || actions.refresh_weather_force
            || actions.refresh_agy_force
            || actions.ensure_gallery_thumbs
            || actions.unregister_hotkeys
            || actions.sync_hotkeys
            || !actions.verify_hotkeys.is_empty()
            || actions.write_clipboard_text.is_some()
            || actions.refresh_clock
            || actions.reposition_and_resize
            || actions.check_fullscreen
            || actions.update_visibility
            || actions.sync_scheduler_geometry.is_some()
            || actions.sync_poll_timers
            || actions.sync_privacy_watcher
            || actions.sync_expiry_timer
            || actions.sync_shelf_expiry_timer
            || actions.notify_visual_change
            || actions.render_now;

        if has_state_intents && let Ok(mut st_guard) = self.state.try_borrow_mut() {
            let st = &mut *st_guard;
            if actions.save_config {
                st.save_config();
            }
            if actions.save_shelf {
                st.save_shelf_dpapi();
            }
            if let Some(en) = actions.set_media_loopback_active.take() {
                st.controller.media.set_loopback_active(en);
            }
            for cmd in std::mem::take(&mut actions.media_commands) {
                st.controller.media.send_command(cmd);
            }
            if let Some(req) = actions.provider_poll_request.take() {
                st.worker.request_providers(req);
            }
            if actions.refresh_weather_force {
                st.controller
                    .weather
                    .maybe_refresh(&st.controller.config, unix_now_secs(), true);
            }
            if actions.refresh_agy_force {
                let now_s = unix_now_secs();
                if st.controller.agy.refresh_local_install_if_due(now_s, true) {
                    st.controller.toolbar_ids = st.controller.compute_toolbar_ids();
                }
                if st
                    .controller
                    .config
                    .is_provider_enabled("agy_quota", st.controller.agy.has_local_install())
                {
                    st.controller
                        .agy
                        .maybe_refresh(&st.controller.config, now_s, true);
                }
            }
            if actions.ensure_gallery_thumbs {
                st.ensure_gallery_thumbs_loaded();
            }
            if actions.unregister_hotkeys {
                st.hotkeys.unregister_all(self.hwnd);
            }
            if actions.sync_hotkeys {
                let failed = st
                    .hotkeys
                    .sync_from_config(self.hwnd, &st.controller.config);
                if actions.check_hotkey_conflicts && !failed.is_empty() {
                    st.report_hotkey_conflicts(&failed, &mut actions);
                }
            }
            for kind in std::mem::take(&mut actions.verify_hotkeys) {
                let binding = st
                    .controller
                    .config
                    .get_hotkey(kind)
                    .and_then(HotkeyBinding::parse)
                    .unwrap_or_else(|| select_verifiable_hotkey(&st.controller.config).1);
                st.begin_hotkey_verification(kind, binding, &mut actions);
            }
            if let Some(text) = actions.write_clipboard_text.take() {
                st.restore_clipboard_text(&text, &mut actions);
            }
            if actions.refresh_clock {
                st.refresh_clock(true, &mut actions);
            }
            if actions.reposition_and_resize {
                st.reposition_and_resize(&mut actions, true);
            }
            if actions.check_fullscreen {
                st.check_fullscreen(&mut actions);
            }
            if actions.update_visibility {
                st.update_visibility(&mut actions);
            }
            if let Some(wake) = actions.sync_scheduler_geometry.take() {
                st.sync_scheduler_geometry(wake);
            }
            if actions.sync_poll_timers {
                st.sync_poll_timers(&mut actions);
            }
            if actions.sync_privacy_watcher {
                st.sync_privacy_watcher();
            }
            if actions.sync_expiry_timer {
                st.sync_expiry_timer(&mut actions);
            }
            if actions.sync_shelf_expiry_timer {
                st.sync_shelf_expiry_timer(&mut actions);
            }
            if actions.notify_visual_change {
                st.notify_visual_change(&mut actions);
            } else if actions.render_now
                && !st.controller.is_hidden
                && !st.controller.is_yielding_fullscreen
            {
                let _ = st.render_now();
            }
        }

        // Phase 2: execute low-level Win32 handle actions with no RefCell borrow held.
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
            let cfg_snap = st.controller.config.clone();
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
            // Join the background worker cleanly before destroying the HWND so it never posts to
            // a torn-down window or leaks GDI/COM resources.
            if let Ok(mut st) = self.state.try_borrow_mut() {
                st.stop_privacy_watcher();
                st.worker.shutdown();
            }
            unsafe {
                let _ = DestroyWindow(self.hwnd);
            }
        }
    }

    fn run_screenshot_flow(&self) {
        let capture_params = {
            if let Ok(mut st) = self.state.try_borrow_mut() {
                if st.controller.is_capturing {
                    None
                } else {
                    st.controller.is_capturing = true;
                    Some((
                        st.controller.config.screenshot.clone(),
                        st.controller.config.language,
                        st.controller.is_hidden,
                        st.controller.is_yielding_fullscreen,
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
                st.controller.is_capturing = false;
                let mut next = PendingActions::default();
                if hid_for_capture
                    && !st.controller.is_hidden
                    && !st.controller.is_yielding_fullscreen
                {
                    next.show_window = Some(true);
                }
                match outcome {
                    Ok(result) => st.handle_screenshot_outcome(result, &mut next),
                    Err(_) => {
                        let msg = match st.controller.config.language {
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
                if st.controller.is_capturing {
                    None
                } else {
                    st.controller.is_capturing = true;
                    Some((
                        st.controller.config.screenshot.clone(),
                        st.controller.is_hidden,
                        st.controller.is_yielding_fullscreen,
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
                st.controller.is_capturing = false;
                let mut next = PendingActions::default();
                if hid_for_capture
                    && !st.controller.is_hidden
                    && !st.controller.is_yielding_fullscreen
                {
                    next.show_window = Some(true);
                }
                match outcome {
                    Ok(result) => st.handle_screenshot_outcome(result, &mut next),
                    Err(_) => {
                        let msg = match st.controller.config.language {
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
                        let shot_cfg = st.controller.config.screenshot.clone();
                        let lang = st.controller.config.language;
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
                                None,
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
                        let msg = match st.controller.config.language {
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
        if st.controller.is_hidden
            || st.controller.is_yielding_fullscreen
            || st.controller.is_capturing
        {
            return (false, None);
        }
        let busy = st.is_animating();
        (busy, st.renderer.frame_waitable_handle())
    }

    fn tick_animation_frame(&self) {
        let actions = {
            let Ok(mut st) = self.state.try_borrow_mut() else {
                return;
            };
            if st.controller.is_hidden
                || st.controller.is_yielding_fullscreen
                || st.controller.is_capturing
            {
                return;
            }
            let now = Instant::now();
            let dt = now.duration_since(st.last_frame).as_secs_f64();
            st.last_frame = now;
            let rm = st.controller.reduced_motion;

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
                st.controller.animator.trigger_absorption(accent, rm);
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

            let a_busy = st.controller.animator.tick(dt, rm);
            let c_busy = st.controller.rolling_clock.update(dt, rm);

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
    controller: IslandController,
    config_path: Option<PathBuf>,
    config_read_only: bool,
    worker: BackgroundWorker,
    io_worker: IoWorker,
    privacy_slot: Arc<PrivacySnapshotSlot>,
    privacy_active_flag: Arc<AtomicBool>,
    privacy_watcher: Option<PrivacyWatcher>,
    thumb_tracker: ThumbDecodeTracker,
    pending_pngs: PendingPngCache,
    copy_tracker: CopyRequestTracker,
    renderer: DCompRenderer,
    hotkeys: HotkeyManager,
    tray: Option<TrayIconHost>,
    drop_target: Option<DropTargetHost>,
    _fg_hook: Option<ForegroundEventHook>,
    start_instant: Instant,
    last_frame: Instant,
    clock_timer_active: bool,
    contrast_timer_interval_ms: Option<u32>,
    contrast_fast_mode: bool,
    follow_cursor_timer_active: bool,
    tracking_mouse_leave: bool,
    leave_grace_active: bool,
    active_monitor_device: String,
    window_rect_px: RectI32,
    last_effective_dpi: f32,
    last_region_shapes: Vec<RegionShapePx>,
    dpi: u32,
    active_fly_in: Option<ActiveFlyIn>,
    pins: PinManager,
    shelf_path: PathBuf,
    settings_host: SettingsWindowHost,
    spectrum_timer_active: bool,
    m4_poll_tick: u64,
}

impl IslandAppState {
    fn now_ms(&self) -> u64 {
        self.start_instant.elapsed().as_millis() as u64
    }

    fn effective_scale(&self) -> f64 {
        (self.dpi.max(48) as f64 / 96.0) * self.controller.config.island_scale.factor()
    }

    fn effective_dpi(&self) -> f32 {
        ((self.dpi.max(48) as f64) * self.controller.config.island_scale.factor()).max(48.0) as f32
    }

    fn save_config(&self) {
        if self.config_read_only {
            return;
        }
        if let Some(path) = &self.config_path {
            let _ = self.controller.config.save_atomic(path);
        }
    }

    fn current_palette(&self) -> ThemePalette {
        self.controller.current_palette()
    }

    fn compute_toolbar_ids(&self) -> Vec<String> {
        self.controller.compute_toolbar_ids()
    }

    fn effective_pill_activities(&self) -> ActivitySet {
        self.controller
            .effective_pill_activities(unix_now_secs(), unix_now_ms())
    }

    fn compute_pill_target_width(&self) -> f64 {
        let renderer = &self.renderer;
        self.controller.pill_target_width_with(
            unix_now_secs(),
            unix_now_ms(),
            |main, rolling_time| renderer.measure_pill_width(main, rolling_time),
        )
    }

    fn is_animating(&self) -> bool {
        self.controller.animator.is_animating()
            || self.controller.rolling_clock.is_animating()
            || self.active_fly_in.is_some()
    }

    fn sync_poll_timers(&mut self, out: &mut PendingActions) {
        let plan = PollTimerPlan::compute(PollTimerInputs {
            is_hidden: self.controller.is_hidden,
            is_yielding_fullscreen: self.controller.is_yielding_fullscreen,
            is_animating: self.is_animating(),
            auto_surface_theme: self.controller.config.surface_theme == SurfaceThemeMode::Auto,
            contrast_fast_mode: self.contrast_fast_mode,
            follow_cursor: self.controller.config.monitor_target == MonitorTargetMode::FollowCursor,
            spectrum_wanted: self.controller.config.pulse_enabled
                && self
                    .controller
                    .media
                    .is_playing_visible(&self.controller.config),
        });

        self.worker.set_suspended(plan.worker_suspended);

        if plan.clock && !self.clock_timer_active {
            out.timers_to_set.push((TIMER_CLOCK, CLOCK_INTERVAL_MS));
            self.clock_timer_active = true;
        } else if !plan.clock && self.clock_timer_active {
            out.timers_to_kill.push(TIMER_CLOCK);
            self.clock_timer_active = false;
        }

        if plan.contrast_interval_ms != self.contrast_timer_interval_ms {
            match plan.contrast_interval_ms {
                Some(interval) => out.timers_to_set.push((TIMER_CONTRAST, interval)),
                None => out.timers_to_kill.push(TIMER_CONTRAST),
            }
            self.contrast_timer_interval_ms = plan.contrast_interval_ms;
        }

        if plan.follow_cursor && !self.follow_cursor_timer_active {
            out.timers_to_set
                .push((TIMER_FOLLOW_CURSOR, FOLLOW_CURSOR_INTERVAL_MS));
            self.follow_cursor_timer_active = true;
        } else if !plan.follow_cursor && self.follow_cursor_timer_active {
            out.timers_to_kill.push(TIMER_FOLLOW_CURSOR);
            self.follow_cursor_timer_active = false;
        }

        if plan.spectrum && !self.spectrum_timer_active {
            out.timers_to_set
                .push((TIMER_SPECTRUM, SPECTRUM_INTERVAL_MS));
            self.spectrum_timer_active = true;
        } else if !plan.spectrum && self.spectrum_timer_active {
            out.timers_to_kill.push(TIMER_SPECTRUM);
            self.spectrum_timer_active = false;
        }
    }

    fn sync_shelf_expiry_timer(&self, out: &mut PendingActions) {
        if !self.controller.config.shelf_enabled {
            out.timers_to_kill.push(TIMER_SHELF_EXPIRY);
            return;
        }
        let next_expiry = self
            .controller
            .shelf
            .next_expiry_unix_secs(&self.controller.config);
        if let Some(wait_ms) = compute_shelf_expiry_wait_ms(next_expiry, unix_now_secs()) {
            out.timers_to_set.push((TIMER_SHELF_EXPIRY, wait_ms));
        } else {
            out.timers_to_kill.push(TIMER_SHELF_EXPIRY);
        }
    }

    fn sync_expiry_timer(&self, out: &mut PendingActions) {
        let now_ms = self.now_ms();
        let next = match (
            self.controller.scheduler.next_deadline_ms(),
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
        if self.controller.animator.is_animating() {
            // Keep a single generous bounding region while springs are in flight so Windows DWM
            // never suffers per-frame SetWindowRgn stalls or clips the expanding squircle against
            // the previous frame's region. Tight G3 squircle HRGN is re-applied once settled.
            let env = RectF64::from_xywh(
                0.0,
                0.0,
                WINDOW_WIDTH_BASE,
                self.controller.animator.window_height_dip(),
            );
            return vec![RegionShapePx::Rect(scale_rect_px(env, scale, 0))];
        }

        let mut shapes = Vec::with_capacity(5);
        let body = self.controller.animator.body_rect();

        if self.controller.animator.visual_state() == IslandVisualState::Dot {
            let sensor = dot_sensor_rect(body);
            shapes.push(RegionShapePx::Rect(scale_rect_px(sensor, scale, 0)));
        } else {
            let r_px = (self.controller.animator.corner_radius() * scale).round() as i32
                + REGION_AA_PAD_PX;
            shapes.push(RegionShapePx::Squircle {
                rect: scale_rect_px(body, scale, REGION_AA_PAD_PX),
                radius_px: r_px.max(0),
            });
        }

        if let Some(split) = self.controller.animator.split_circle_rect() {
            let r_px = (split.width() * 0.5 * scale).round() as i32 + REGION_AA_PAD_PX;
            shapes.push(RegionShapePx::Squircle {
                rect: scale_rect_px(split, scale, REGION_AA_PAD_PX),
                radius_px: r_px.max(0),
            });
        }
        if let Some(bridge) = self.controller.animator.split_bridge_rect() {
            shapes.push(RegionShapePx::Rect(scale_rect_px(bridge, scale, 1)));
        }
        if let Some(tb) = self
            .controller
            .animator
            .toolbar_layout(self.controller.toolbar_ids.len())
        {
            let s = self.controller.animator.toolbar_scale.current().max(1.0);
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
        if let Some(tb_bridge) = self
            .controller
            .animator
            .toolbar_bridge_rect(self.controller.toolbar_ids.len())
        {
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
        if self.controller.animator.is_toolbar_open() {
            self.controller.toolbar_ids = self.compute_toolbar_ids();
        }
        let animating = self.is_animating();
        let required_h_px =
            (self.controller.animator.window_height_dip() * self.effective_scale()).ceil() as i32;
        if !animating || required_h_px > self.window_rect_px.height {
            self.reposition_and_resize(out, false);
        }
        self.queue_region_if_changed(out);
        self.sync_poll_timers(out);
        // When animating, let the waitable-swapchain main loop drive VSync-paced frames directly
        // instead of consuming a swapchain Present synchronously inside WndProc.
        if !animating && !self.controller.is_hidden && !self.controller.is_yielding_fullscreen {
            let _ = self.render_now();
        }
    }

    fn refresh_clock(&mut self, force_render: bool, out: &mut PendingActions) {
        let snap = sample_local_clock(self.controller.config.language);
        let hm_changed =
            self.controller.clock.snapshot().map(|s| s.hm.as_str()) != Some(snap.hm.as_str());
        let subtitle_changed = self
            .controller
            .clock
            .snapshot()
            .map(|s| s.subtitle.as_str())
            != Some(snap.subtitle.as_str());
        let sec_changed = self.controller.clock.snapshot().map(|s| s.second) != Some(snap.second);
        let expanded = self.controller.animator.visual_state() == IslandVisualState::Expanded;

        let rm = self.controller.reduced_motion;
        self.controller.rolling_clock.set_text(&snap.hm, rm);
        self.controller.clock.set_snapshot(snap);
        if let Some(act) = self.controller.clock.peek() {
            let now_ms = self.now_ms();
            let _ = self.controller.scheduler.upsert("clock", act, now_ms);
        }

        if (hm_changed || subtitle_changed)
            && self.controller.animator.visual_state() == IslandVisualState::Pill
        {
            let target_w = self.compute_pill_target_width();
            self.controller
                .animator
                .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
            self.notify_visual_change(out);
            return;
        }

        if (force_render || hm_changed || subtitle_changed || (expanded && sec_changed))
            && !self.controller.is_hidden
            && !self.controller.is_yielding_fullscreen
        {
            let _ = self.render_now();
        }
    }

    fn reposition_and_resize(&mut self, out: &mut PendingActions, force_monitor_check: bool) {
        let monitors = enumerate_monitors();
        let cursor = get_cursor_pos();
        let Some(monitor) = select_target_monitor(
            &monitors,
            self.controller.config.monitor_target,
            self.controller.config.target_monitor_device_name.as_deref(),
            cursor,
        ) else {
            return;
        };

        let target_h = self.controller.animator.window_height_dip();
        let rect = calculate_island_window_rect(
            monitor,
            WINDOW_WIDTH_BASE,
            target_h,
            self.controller.config.island_scale,
        );
        let monitor_changed = monitor.device_name != self.active_monitor_device;
        self.active_monitor_device = monitor.device_name.clone();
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
            if !self.controller.is_hidden && !self.controller.is_yielding_fullscreen {
                // Always repaint immediately after ResizeBuffers so the island never flashes blank.
                let _ = self.render_now();
            }
        }

        if (monitor_changed || force_monitor_check) && !self.controller.is_hidden {
            self.check_fullscreen(out);
        }
    }

    fn update_visibility(&mut self, out: &mut PendingActions) {
        let should_show = !self.controller.is_hidden && !self.controller.is_yielding_fullscreen;
        let was_suspended = !self.clock_timer_active;
        out.show_window = Some(should_show);
        if !should_show {
            self.controller.media.set_loopback_active(false);
        }
        self.sync_poll_timers(out);
        if should_show {
            if was_suspended {
                self.refresh_clock(false, out);
                self.request_full_background_poll(false);
            }
            self.queue_region_if_changed(out);
            let _ = self.render_now();
            self.mark_frame_start();
        }
    }

    fn mark_frame_start(&mut self) {
        self.last_frame = Instant::now();
    }

    fn wake_from_dot_if_needed(&mut self) {
        if self.controller.config.dot_mode {
            self.controller.config.dot_mode = false;
            self.save_config();
        }
    }

    fn render_now(&mut self) -> Result<(), RenderError> {
        let now_unix_secs = unix_now_secs();
        let now_unix_ms = unix_now_ms();
        let expanded = self.controller.animator.visual_state() == IslandVisualState::Expanded;
        let expand_progress = self.controller.animator.expand_progress();
        let resolved_panel = self.controller.resolve_expanded_panel();
        if expanded {
            if resolved_panel != self.controller.last_expanded_panel {
                self.controller.storage_pagers.reset_all();
            }
            self.controller.last_expanded_panel = resolved_panel;
        }
        // Keep rendering the outgoing expanded panel while collapsing (expand_progress > 0.16)
        // so d2d_draw crossfades it out cleanly instead of snapping away on frame 0.
        let panel_visible = expanded || expand_progress > 0.16;
        if !panel_visible {
            self.controller.storage_pagers.reset_all();
        }
        let active_panel_for_draw = if expanded {
            resolved_panel
        } else {
            self.controller.last_expanded_panel
        };

        let toolbar_selected = if self.controller.active_panel != ExpandedPanel::Auto {
            self.controller.active_panel
        } else {
            resolved_panel
        };
        let toolbar = self
            .controller
            .animator
            .toolbar_layout(self.controller.toolbar_ids.len())
            .map(|layout| ToolbarRenderState {
                shell_rect: layout.shell_rect,
                buttons: layout
                    .button_rects
                    .into_iter()
                    .enumerate()
                    .map(|(idx, rect)| {
                        let id = &self.controller.toolbar_ids[idx];
                        let active = (expanded
                            || self.controller.active_panel != ExpandedPanel::Auto)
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
                            glyph: IslandController::toolbar_glyph(id).to_string(),
                            hovered: self.controller.hovered_toolbar_idx == Some(idx),
                            active,
                            disabled: false,
                        }
                    })
                    .collect(),
                scale: self.controller.animator.toolbar_scale.current(),
                opacity: self.controller.animator.toolbar_opacity.current(),
            });

        let expanded_clock = if panel_visible && active_panel_for_draw == ExpandedPanel::Clock {
            self.controller.clock.snapshot().map(|s| ExpandedClockView {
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
            self.controller.screenshot_thumb.clone().or_else(|| {
                self.controller
                    .shelf
                    .screenshots
                    .first()
                    .and_then(|s| self.controller.gallery_thumbs.get(&s.id).cloned())
            })
        } else {
            None
        };
        let screenshot_gallery_view =
            if panel_visible && active_panel_for_draw == ExpandedPanel::Screenshots {
                Some(self.controller.build_screenshot_gallery_view())
            } else {
                None
            };

        let privacy_dots = if self.controller.config.is_provider_enabled("privacy", true) {
            let priv_snap = self.controller.privacy.snapshot();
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
        let media_view = self
            .controller
            .build_media_render_view(show_expanded_media, now_unix_ms);
        let shelf_view = if panel_visible {
            match active_panel_for_draw {
                ExpandedPanel::ShelfClipboard => {
                    Some(self.controller.build_shelf_render_view(false))
                }
                ExpandedPanel::ShelfFiles => Some(self.controller.build_shelf_render_view(true)),
                _ => None,
            }
        } else {
            None
        };
        let weather_view = if panel_visible && active_panel_for_draw == ExpandedPanel::Weather {
            Some(self.controller.build_weather_render_view(now_unix_secs))
        } else {
            None
        };
        let power_view = if panel_visible && active_panel_for_draw == ExpandedPanel::Power {
            Some(self.controller.build_power_render_view())
        } else {
            None
        };
        let agy_view = if panel_visible && active_panel_for_draw == ExpandedPanel::AgyQuota {
            Some(self.controller.build_agy_render_view(now_unix_ms))
        } else {
            None
        };
        let drop_hover_label = match self.controller.config.language {
            UiLanguage::Zh => "松手放入文件中转站".into(),
            UiLanguage::En => "Drop files into File Shelf".into(),
        };

        let frame = IslandFrameState {
            body_rect: self.controller.animator.body_rect(),
            corner_radius: self.controller.animator.corner_radius(),
            split_rect: self.controller.animator.split_circle_rect(),
            split_scale: self.controller.animator.split_scale.current(),
            toolbar,
            rolling_clock_chars: self.controller.rolling_clock.chars().to_vec(),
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
            dot_mode: self.controller.animator.visual_state() == IslandVisualState::Dot,
            content_opacity: self.controller.animator.content_opacity.current(),
            absorption_pulse: self.controller.animator.absorption_pulse,
            absorption_color: self.controller.animator.absorption_color,
            drop_hover_glow: self.controller.animator.drop_hover_glow.current(),
            drop_hover_label,
            morph_energy: self.controller.animator.morph_velocity_energy(),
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

    fn sync_scheduler_geometry(&mut self, wake_from_dot: bool) {
        let rm = self.controller.reduced_motion;
        let is_split = self.controller.scheduler.peek_set().is_split();
        self.controller.animator.set_split_active(is_split, rm);

        let non_clock_main = self
            .controller
            .scheduler
            .peek_main()
            .is_some_and(|m| m.provider_id != "clock");
        match self.controller.animator.visual_state() {
            IslandVisualState::Dot if wake_from_dot && (non_clock_main || is_split) => {
                let target_w = self.compute_pill_target_width();
                self.controller.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    rm,
                );
            }
            IslandVisualState::Pill => {
                let target_w = self.compute_pill_target_width();
                self.controller.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    rm,
                );
            }
            _ => {}
        }
    }

    /// Schedules non-blocking background thumbnail decodes for persisted screenshots on the
    /// visible gallery page, deduplicating in-flight IDs and prioritizing the current page.
    fn ensure_gallery_thumbs_loaded(&mut self) {
        let total = self.controller.shelf.screenshots.len();
        let range = self
            .controller
            .storage_pagers
            .screenshots
            .visible_range(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let visible: Vec<(u64, String)> = self.controller.shelf.screenshots[range]
            .iter()
            .map(|s| (s.id, s.path.clone()))
            .collect();
        let missing = self.thumb_tracker.collect_missing_visible(
            &visible,
            &self.controller.gallery_thumbs,
            &self.pending_pngs,
        );
        if !missing.is_empty() {
            self.io_worker.enqueue_visible_thumbs(missing);
        }
    }

    /// Launches a GPU-accelerated S-curve fly-in animation from `start_rect_px` into the Dynamic Island.
    fn start_fly_in(
        &mut self,
        kind: FlyInKind,
        start_rect_px: RectI32,
        thumb: Option<&ThumbnailPreview>,
    ) {
        if self.controller.is_hidden
            || self.controller.is_yielding_fullscreen
            || self.controller.is_capturing
        {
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
        let body = self.controller.animator.body_rect();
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
            self.controller.reduced_motion,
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
        let renderer = &self.renderer;
        self.controller.show_transient_notice_for(
            id,
            glyph,
            title,
            duration_ms,
            now_ms,
            unix_now_secs(),
            unix_now_ms(),
            out,
            |m, r| renderer.measure_pill_width(m, r),
        );
    }

    fn report_hotkey_conflicts(
        &mut self,
        failed: &[(HotkeyKind, String)],
        out: &mut PendingActions,
    ) {
        let now_ms = self.now_ms();
        let renderer = &self.renderer;
        self.controller.report_hotkey_conflicts(
            failed,
            now_ms,
            unix_now_secs(),
            unix_now_ms(),
            out,
            |m, r| renderer.measure_pill_width(m, r),
        );
    }

    fn restore_clipboard_text(&mut self, text: &str, out: &mut PendingActions) {
        if let Ok(seq) = clipboard::win32::write_text_to_clipboard(self.hwnd, text) {
            self.controller.shelf.record_self_write_sequence(seq);
            let rm = self.controller.reduced_motion;
            self.controller
                .animator
                .trigger_absorption(Rgba::rgb(0x38, 0xBD, 0xF8), rm);
            let msg = match self.controller.config.language {
                UiLanguage::Zh => "已恢复到剪贴板",
                UiLanguage::En => "Restored to clipboard",
            };
            self.show_transient_notice("shelf:copy", "\u{E8C8}", msg, out);
        }
    }

    /// Starts the live 6-second hotkey anti-hijack verification flow and arms `TIMER_EXPIRY`.
    fn begin_hotkey_verification(
        &mut self,
        kind: HotkeyKind,
        candidate: HotkeyBinding,
        out: &mut PendingActions,
    ) {
        if self.controller.is_hidden {
            self.controller.is_hidden = false;
            self.update_visibility(out);
        }
        let now_ms = self.now_ms();
        let label = candidate.label.clone();
        if self
            .hotkeys
            .begin_verification(self.hwnd, kind, candidate, now_ms)
        {
            let msg = match self.controller.config.language {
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
            let msg = match self.controller.config.language {
                UiLanguage::Zh => format!("快捷键 {label} 已被占用"),
                UiLanguage::En => format!("Hotkey {label} is in use"),
            };
            self.show_transient_notice_for("hk:conflict", "\u{E7BA}", &msg, 2_600, now_ms, out);
        }
        self.sync_expiry_timer(out);
    }

    fn handle_hotkey(&mut self, kind: HotkeyKind, out: &mut PendingActions) {
        let now_ms = self.now_ms();
        let renderer = &self.renderer;
        self.controller
            .handle_hotkey(kind, now_ms, unix_now_secs(), unix_now_ms(), out, |m, r| {
                renderer.measure_pill_width(m, r)
            });
    }

    fn present_screenshot_capsule(
        &mut self,
        mut res: CaptureResult,
        pinned: bool,
        pin_failed: bool,
        out: &mut PendingActions,
    ) {
        let selection_px = res.selection_px;
        let now_ms = self.now_ms();
        let now_secs = unix_now_secs();
        let now_unix_ms = unix_now_ms();

        // Ensure every completed screenshot has a persistent file for the Screenshot Gallery
        // (even copy-only screenshots), offloading disk creation/atomic write to the I/O worker
        // while keeping an in-memory PNG fallback for immediate copy clicks.
        let gallery_path: Option<PathBuf> = if let Some(saved) = res.saved_path.clone() {
            Some(saved)
        } else if !res.png_bytes.is_empty() {
            let dir = clipboard::win32::default_screenshots_dir();
            let file_path = dir.join(format!("DLAND_shot_{now_unix_ms}.png"));
            let png_arc: Arc<[u8]> = Arc::from(std::mem::take(&mut res.png_bytes));
            self.pending_pngs
                .insert(file_path.clone(), Arc::clone(&png_arc));
            self.io_worker.enqueue_png_write(PngWriteRequest {
                path: file_path.clone(),
                png_bytes: png_arc,
            });
            Some(file_path)
        } else {
            res.drag_file_path.clone()
        };

        let renderer = &self.renderer;
        self.controller.apply_screenshot_capsule(
            res,
            gallery_path,
            pinned,
            pin_failed,
            now_ms,
            now_secs,
            now_unix_ms,
            out,
            |m, r| renderer.measure_pill_width(m, r),
        );

        // Launch the sweeping S-curve fly-in animation from the screenshot region into the island!
        let thumb_clone = self.controller.screenshot_thumb.clone();
        self.start_fly_in(
            FlyInKind::Screenshot {
                accent: Rgba::rgb(0x10, 0xE8, 0x8A),
            },
            selection_px,
            thumb_clone.as_ref(),
        );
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
                let shot_cfg = self.controller.config.screenshot.clone();
                let lang = self.controller.config.language;
                // Move pixel ownership into PinManager (zero 32MB+ clone); when beautified,
                // hand over the raw un-beautified pixels so the pin menu stays 100% reversible
                // and transfer the already-rendered beautified frame in `result.bgra` to avoid
                // calling `apply_beautify_frame` a second time.
                let (pin_w, pin_h, pin_bgra, initial_beautified_frame) =
                    if let Some((rw, rh, rbgra)) = raw_unbeautified {
                        let pre_rendered = if beautified && !result.bgra.is_empty() {
                            Some((
                                result.width,
                                result.height,
                                std::mem::take(&mut result.bgra),
                            ))
                        } else {
                            None
                        };
                        (rw, rh, rbgra, pre_rendered)
                    } else {
                        (
                            result.width,
                            result.height,
                            std::mem::take(&mut result.bgra),
                            None,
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
                        initial_beautified_frame,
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
                if self.controller.is_hidden {
                    self.controller.is_hidden = false;
                    self.update_visibility(out);
                }
                let chars = text.chars().count();
                let (glyph, msg) = match (self.controller.config.language, copied, qr_count > 0) {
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
                if self.controller.is_hidden {
                    self.controller.is_hidden = false;
                    self.update_visibility(out);
                }
                let (glyph, msg) = match (self.controller.config.language, copied) {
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
                let msg = match self.controller.config.language {
                    UiLanguage::Zh => "已关闭全部贴图窗口",
                    UiLanguage::En => "Closed all pin windows",
                };
                self.show_transient_notice("shot:pins:closed", "\u{E711}", msg, out);
            }
            TrayCommand::ToggleHideIsland => {
                self.controller.is_hidden = !self.controller.is_hidden;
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
        if self.controller.is_capturing {
            return;
        }
        let next_yield =
            should_yield_to_fullscreen(self.hwnd, self.controller.config.fullscreen_behavior, None);
        if next_yield != self.controller.is_yielding_fullscreen {
            self.controller.is_yielding_fullscreen = next_yield;
            self.update_visibility(out);
        } else if !self.controller.is_hidden && !self.controller.is_yielding_fullscreen {
            out.raise_topmost = true;
        }
    }

    fn sample_contrast(&mut self, _out: &mut PendingActions) {
        if self.controller.config.surface_theme != SurfaceThemeMode::Auto
            || self.controller.is_hidden
            || self.controller.is_yielding_fullscreen
            || self.is_animating()
        {
            return;
        }
        let scale = self.effective_scale();
        let body = self.controller.animator.body_rect();
        let monitors = enumerate_monitors();
        let Some(monitor) = monitors
            .iter()
            .find(|m| m.device_name == self.active_monitor_device)
            .or_else(|| monitors.first())
        else {
            return;
        };

        let mut wr = RECT::default();
        if unsafe { GetWindowRect(self.hwnd, &mut wr) }.is_err() {
            return;
        }
        let island_px = RectI32::new(
            wr.left + (body.left * scale).round() as i32,
            wr.top + (body.top * scale).round() as i32,
            (body.width() * scale).round() as i32,
            (body.height() * scale).round() as i32,
        );

        self.worker.request_backdrop(BackdropRequest {
            island_rect_px: island_px,
            monitor_rect_px: monitor.monitor_rect,
        });
    }

    fn apply_worker_backdrop_result(&mut self, out: &mut PendingActions) {
        let Some(sample) = self.worker.take_backdrop_result() else {
            return;
        };
        if self.controller.config.surface_theme != SurfaceThemeMode::Auto
            || self.controller.is_hidden
            || self.controller.is_yielding_fullscreen
        {
            return;
        }
        let before = self.controller.contrast.is_light_surface();
        let after = self.controller.contrast.update(sample.luminance);
        let want_fast = self.controller.contrast.has_pending_flip();
        if want_fast != self.contrast_fast_mode {
            self.contrast_fast_mode = want_fast;
            self.sync_poll_timers(out);
        }
        if after != before {
            let _ = self.render_now();
        }
    }

    fn request_full_background_poll(&self, include_audio_devices: bool) {
        let req = ProviderPollRequest {
            poll_volume: self.controller.config.is_provider_enabled("volume", true),
            poll_audio_devices: include_audio_devices,
            poll_network: self.controller.config.is_provider_enabled("network", true),
            switch_audio_output_id: None,
        };
        self.worker.request_providers(req);
    }

    fn sync_privacy_watcher(&mut self) {
        let enabled = self.controller.config.is_provider_enabled("privacy", true);
        if enabled {
            if self.privacy_watcher.is_some() {
                return;
            }
            let active_flag = Arc::new(AtomicBool::new(true));
            let cb_active = Arc::clone(&active_flag);
            let cb_slot = Arc::clone(&self.privacy_slot);
            let hwnd_raw = self.hwnd.0 as usize;
            self.privacy_active_flag = active_flag;
            self.privacy_watcher = PrivacyWatcher::spawn(move |snap| {
                if !cb_active.load(Ordering::SeqCst) {
                    return;
                }
                if cb_slot.publish(snap) && cb_active.load(Ordering::SeqCst) {
                    let target_hwnd = HWND(hwnd_raw as *mut core::ffi::c_void);
                    unsafe {
                        let _ = PostMessageW(
                            Some(target_hwnd),
                            WM_WORKER_PRIVACY,
                            WPARAM(0),
                            LPARAM(0),
                        );
                    }
                }
            });
        } else {
            self.stop_privacy_watcher();
        }
    }

    fn stop_privacy_watcher(&mut self) {
        self.privacy_active_flag.store(false, Ordering::SeqCst);
        if let Some(mut watcher) = self.privacy_watcher.take() {
            watcher.shutdown();
        }
        self.privacy_slot.clear();
    }

    fn apply_worker_privacy_result(&mut self, out: &mut PendingActions) {
        let Some(priv_snap) = self.privacy_slot.take() else {
            return;
        };
        if !self.controller.config.is_provider_enabled("privacy", true) {
            return;
        }
        let now_ms = self.now_ms();
        let lang = self.controller.config.language;
        let (prev_mic, prev_cam) = {
            let p = self.controller.privacy.snapshot();
            (p.mic_active, p.cam_active)
        };
        let (next_mic, next_cam) = (priv_snap.mic_active, priv_snap.cam_active);
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        if let Some(act) = self.controller.privacy.update_sample(priv_snap, lang) {
            let _ = self.controller.scheduler.upsert("privacy", act, now_ms);
            visual_dirty = true;
            wake_from_dot = true;
        } else if prev_mic != next_mic || prev_cam != next_cam {
            visual_dirty = true;
        }
        self.sync_expiry_timer(out);
        if visual_dirty {
            self.sync_scheduler_geometry(wake_from_dot);
            self.notify_visual_change(out);
        }
    }

    fn apply_worker_provider_results(&mut self, out: &mut PendingActions) {
        let Some(res) = self.worker.take_provider_result() else {
            return;
        };
        let now_ms = self.now_ms();
        let lang = self.controller.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let mut switched_notice: Option<String> = None;

        if let Some(devices) = res.audio_devices
            && self.controller.audio_devices != devices
        {
            self.controller.audio_devices = devices;
            visual_dirty = true;
        }

        if let Some(switched_name) = res.switched_audio_device_name {
            self.controller.media.notify_audio_device_changed();
            switched_notice = Some(switched_name);
            visual_dirty = true;
        }

        if let Some(net_opt) = res.network
            && self.controller.config.is_provider_enabled("network", true)
            && let Some(net_state) = net_opt
            && let Some(act) = self.controller.network.update_sample(net_state, lang)
            && self
                .controller
                .scheduler
                .upsert("network", act, now_ms)
                .is_some()
        {
            visual_dirty = true;
            wake_from_dot = true;
        }

        if let Some(vol_opt) = res.volume
            && self.controller.config.is_provider_enabled("volume", true)
            && let Some(vol_snap) = vol_opt
        {
            let prev_dev = self
                .controller
                .volume
                .snapshot()
                .map(|s| s.device_name.clone())
                .unwrap_or_default();
            let next_dev = vol_snap.device_name.clone();
            let device_switched =
                !prev_dev.is_empty() && !next_dev.is_empty() && prev_dev != next_dev;
            if let Some(act) = self.controller.volume.update_sample(vol_snap, lang)
                && self
                    .controller
                    .scheduler
                    .upsert("volume", act, now_ms)
                    .is_some()
            {
                visual_dirty = true;
                wake_from_dot = true;
            }
            if device_switched && switched_notice.is_none() {
                self.worker.request_providers(ProviderPollRequest {
                    poll_audio_devices: true,
                    ..Default::default()
                });
                self.controller.media.notify_audio_device_changed();
                visual_dirty = true;
            }
        }

        if let Some(name) = switched_notice {
            let msg = match lang {
                UiLanguage::Zh => format!("已切换输出: {name}"),
                UiLanguage::En => format!("Output: {name}"),
            };
            self.show_transient_notice("vol:out:sw", "\u{E7F5}", &msg, out);
        }

        self.sync_expiry_timer(out);
        if visual_dirty {
            self.sync_scheduler_geometry(wake_from_dot);
            self.notify_visual_change(out);
        }
    }

    fn save_shelf_dpapi(&self) {
        self.io_worker
            .schedule_shelf_save(self.controller.shelf.clone(), self.shelf_path.clone());
    }

    fn save_shelf_dpapi_sync(&self) {
        let _ = clipboard::win32::save_store_dpapi(&self.controller.shelf, &self.shelf_path);
    }

    fn open_or_toggle_panel(&mut self, panel: ExpandedPanel, out: &mut PendingActions) {
        let renderer = &self.renderer;
        self.controller
            .open_or_toggle_panel(panel, unix_now_secs(), unix_now_ms(), out, |m, r| {
                renderer.measure_pill_width(m, r)
            });
    }

    fn poll_m4_providers(&mut self, out: &mut PendingActions) {
        self.m4_poll_tick = self.m4_poll_tick.wrapping_add(1);
        let now_ms = self.now_ms();
        let now_unix_secs = unix_now_secs();
        let now_unix_ms = unix_now_ms();
        let lang = self.controller.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let mut media_changed = false;

        // Drain any pending Settings updates; shelf expiry is handled by single-shot
        // `TIMER_SHELF_EXPIRY` rather than unconditional 1s polling.
        self.apply_settings_updates(out);

        let visible = !self.controller.is_hidden && !self.controller.is_yielding_fullscreen;
        if visible {
            // 1. Power / Battery / Win11 Energy Saver
            if self.controller.config.is_provider_enabled("power", true) {
                if let Some(snap) = dland_providers::power::win32::sample_power_status()
                    && let Some((_ev, act)) = self.controller.power.update_sample(snap, lang)
                    && self
                        .controller
                        .scheduler
                        .upsert("power", act, now_ms)
                        .is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else if self.controller.scheduler.clear("power", now_ms).is_some() {
                visual_dirty = true;
            }

            // 2-3. Offload Network (every 3s) and Volume (every 1s) to the dedicated background
            // worker thread so COM/RPC never block the UI thread. Privacy monitoring runs on its
            // own event-driven `dland-privacy-watcher` thread via `RegNotifyChangeKeyValue`.
            let mut bg_req = ProviderPollRequest::default();
            if !self.controller.config.is_provider_enabled("privacy", true)
                && self.controller.scheduler.clear("privacy", now_ms).is_some()
            {
                visual_dirty = true;
            }

            if self.controller.config.is_provider_enabled("network", true) {
                if self.m4_poll_tick % 3 == 1 {
                    bg_req.poll_network = true;
                }
            } else if self.controller.scheduler.clear("network", now_ms).is_some() {
                visual_dirty = true;
            }

            if self.controller.config.is_provider_enabled("volume", true) {
                bg_req.poll_volume = true;
            } else if self.controller.scheduler.clear("volume", now_ms).is_some() {
                visual_dirty = true;
            }

            if !bg_req.is_empty() {
                self.worker.request_providers(bg_req);
            }

            // 5. CapsLock / NumLock side alerts
            if self
                .controller
                .config
                .is_provider_enabled("side_alerts", true)
            {
                let lock_snap = dland_providers::side_alerts::win32::sample_lock_keys();
                if let Some(act) = self.controller.side_alerts.update_sample(lock_snap, lang)
                    && self
                        .controller
                        .scheduler
                        .upsert("side_alerts", act, now_ms)
                        .is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else if self
                .controller
                .scheduler
                .clear("side_alerts", now_ms)
                .is_some()
            {
                visual_dirty = true;
            }

            // 6. Media (GSMTC + opt-in Lyrics + playback-only WASAPI FFT)
            let was_playing = self
                .controller
                .media
                .latest()
                .is_some_and(|s| s.playback == MediaPlaybackState::Playing);
            let is_headphone = self.controller.current_output_is_headphone();
            media_changed = self
                .controller
                .media
                .poll_updates(&self.controller.config, is_headphone);
            if self.controller.reconcile_media_state(
                was_playing,
                media_changed,
                now_ms,
                now_unix_ms,
            ) {
                visual_dirty = true;
            }

            // 7. Opt-in Open-Meteo Weather (0 requests when weather_enabled == false)
            self.controller
                .weather
                .maybe_refresh(&self.controller.config, now_unix_secs, false);
            if self.controller.weather.poll_updates() {
                visual_dirty = true;
            }
            if self.controller.config.weather_enabled {
                if let Some(w_act) = self.controller.weather.to_activity(lang)
                    && self
                        .controller
                        .scheduler
                        .upsert("weather", w_act, now_ms)
                        .is_some()
                {
                    visual_dirty = true;
                }
            } else if self.controller.scheduler.clear("weather", now_ms).is_some() {
                visual_dirty = true;
            }

            // 8. Local Read-Only Antigravity (AGY) Quota / Context / Checklist Monitor
            if !self.controller.config.providers.contains_key("agy_quota")
                && self
                    .controller
                    .agy
                    .refresh_local_install_if_due(now_unix_secs, false)
            {
                self.controller.toolbar_ids = self.controller.compute_toolbar_ids();
                visual_dirty = true;
            }
            let agy_enabled = self
                .controller
                .config
                .is_provider_enabled("agy_quota", self.controller.agy.has_local_install());
            if agy_enabled {
                self.controller
                    .agy
                    .maybe_refresh(&self.controller.config, now_unix_secs, false);
                if self.controller.agy.poll_updates() {
                    self.controller.toolbar_ids = self.controller.compute_toolbar_ids();
                    visual_dirty = true;
                }
                if let Some(run_act) = self.controller.agy.to_running_activity(lang) {
                    if self
                        .controller
                        .scheduler
                        .upsert("agy_quota", run_act, now_ms)
                        .is_some()
                    {
                        visual_dirty = true;
                    }
                } else if self
                    .controller
                    .scheduler
                    .clear("agy_quota", now_ms)
                    .is_some()
                {
                    visual_dirty = true;
                }
                if let Some(alert_act) = self.controller.agy.take_critical_alert(lang)
                    && self
                        .controller
                        .scheduler
                        .upsert("agy_alert", alert_act, now_ms)
                        .is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else {
                self.controller.agy.clear();
                if self
                    .controller
                    .scheduler
                    .clear("agy_quota", now_ms)
                    .is_some()
                {
                    visual_dirty = true;
                }
                if self
                    .controller
                    .scheduler
                    .clear("agy_alert", now_ms)
                    .is_some()
                {
                    visual_dirty = true;
                }
            }
        } else {
            self.controller.media.set_loopback_active(false);
        }

        self.sync_poll_timers(out);
        self.sync_expiry_timer(out);

        if visual_dirty || media_changed {
            self.sync_scheduler_geometry(wake_from_dot);
            self.notify_visual_change(out);
        }
    }

    fn poll_media_spectrum_tick(&mut self, out: &mut PendingActions) {
        let is_headphone = self.controller.current_output_is_headphone();
        let media_changed = self
            .controller
            .media
            .poll_updates(&self.controller.config, is_headphone);
        let cover_mismatch = self
            .controller
            .media
            .latest()
            .is_some_and(|s| s.cover.is_some() != self.controller.cover_thumb.is_some());
        if media_changed || cover_mismatch {
            self.controller.sync_media_cover_cache();
        }

        let now_unix_ms = unix_now_ms();
        let cur_lyric_pair = self
            .controller
            .media
            .current_lyric_pair(&self.controller.config, now_unix_ms);
        let lyric_changed = cur_lyric_pair != self.controller.last_media_lyric_pair;
        if lyric_changed {
            self.controller.last_media_lyric_pair = cur_lyric_pair;
        }

        if media_changed || lyric_changed {
            let now_ms = self.now_ms();
            let sched_changed = if let Some(media_act) = self
                .controller
                .media
                .to_activity(&self.controller.config, now_unix_ms)
            {
                self.controller
                    .scheduler
                    .upsert("media", media_act, now_ms)
                    .is_some()
            } else {
                self.controller.scheduler.clear("media", now_ms).is_some()
            };
            if sched_changed {
                self.mark_frame_start();
                self.sync_scheduler_geometry(false);
                self.queue_region_if_changed(out);
            }
        }

        self.sync_poll_timers(out);
        if (media_changed || lyric_changed || cover_mismatch)
            && !self.controller.is_hidden
            && !self.controller.is_yielding_fullscreen
        {
            let _ = self.render_now();
        }
    }

    fn on_clipboard_update(&mut self, out: &mut PendingActions) {
        if !self.controller.config.shelf_enabled || self.controller.is_capturing {
            return;
        }
        let seq = clipboard::win32::clipboard_sequence_number();
        if self.controller.shelf.consume_self_write(seq) {
            return;
        }
        let now_secs = unix_now_secs();
        // Clipboard history captures copied TEXT only; File Shelf (中转站) is populated strictly
        // by files manually dragged and dropped onto the Dynamic Island.
        let copied_preview = match clipboard::win32::read_clipboard_payload(self.hwnd) {
            clipboard::win32::ClipboardPayload::Text(text) => self
                .controller
                .shelf
                .push_text_with_preview(&text, now_secs)
                .map(|preview| preview.chars().take(34).collect::<String>()),
            clipboard::win32::ClipboardPayload::Files(_)
            | clipboard::win32::ClipboardPayload::Empty => None,
        };
        if let Some(preview) = copied_preview {
            self.controller
                .shelf
                .prune_expired(&self.controller.config, now_secs);
            self.controller
                .storage_pagers
                .reset_panel(StoragePanelKind::Clipboard);
            self.save_shelf_dpapi();
            self.sync_shelf_expiry_timer(out);

            // Launch sweeping S-curve fly-in animation from cursor into the Dynamic Island!
            if !self.controller.is_hidden && !self.controller.is_yielding_fullscreen {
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
            let now_ms = self.now_ms();
            let _ = self.controller.scheduler.clear("screenshot", now_ms);
            self.controller.active_panel = ExpandedPanel::ShelfClipboard;
            if self.controller.animator.visual_state() == IslandVisualState::Expanded {
                self.notify_visual_change(out);
            } else {
                let target_w = self.compute_pill_target_width();
                let rm = self.controller.reduced_motion;
                self.controller.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    rm,
                );
                self.notify_visual_change(out);
            }
        }
    }

    fn on_device_change(&mut self, wparam: usize, lparam: isize, out: &mut PendingActions) {
        if !self.controller.config.is_provider_enabled("usb", true) {
            return;
        }
        let events = dland_providers::usb::win32::parse_wm_devicechange(wparam, lparam);
        let now_ms = self.now_ms();
        let lang = self.controller.config.language;
        let mut dirty = false;
        for ev in &events {
            let act = self.controller.usb.on_volume_event(ev, lang);
            if self
                .controller
                .scheduler
                .upsert("usb", act, now_ms)
                .is_some()
            {
                dirty = true;
            }
        }
        if dirty {
            if self.controller.is_hidden {
                self.controller.is_hidden = false;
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
            self.controller.animator.visual_state(),
            self.controller.active_storage_panel(),
            self.controller.animator.body_rect(),
            cursor_dip,
            self.controller.pending_drag_start.is_some(),
        ) {
            let (total, page_size) = match panel {
                StoragePanelKind::Clipboard => {
                    (self.controller.shelf.clipboard.len(), SHELF_VISIBLE_ROWS)
                }
                StoragePanelKind::Files => (self.controller.shelf.files.len(), SHELF_VISIBLE_ROWS),
                StoragePanelKind::Screenshots => (
                    self.controller.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                ),
            };
            if self
                .controller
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
        if !self.controller.config.is_provider_enabled("volume", true) {
            return true;
        }
        let step = if delta > 0 { 0.04 } else { -0.04 };
        let lang = self.controller.config.language;
        if let Some(snap) = dland_providers::volume::win32::step_master_volume(step)
            && let Some(act) = self.controller.volume.update_sample(snap, lang)
        {
            let now_ms = self.now_ms();
            if self
                .controller
                .scheduler
                .upsert("volume", act, now_ms)
                .is_some()
            {
                self.sync_scheduler_geometry(true);
                self.sync_expiry_timer(out);
                self.notify_visual_change(out);
            }
        }
        true
    }

    fn copy_stored_screenshot_to_clipboard(&mut self, path: &Path, _out: &mut PendingActions) {
        let request_id = self.copy_tracker.next_request_id();
        let in_memory_png = self.pending_pngs.get(path);
        self.io_worker
            .enqueue_copy_screenshot(CopyScreenshotRequest {
                request_id,
                path: path.to_path_buf(),
                in_memory_png,
            });
    }

    fn apply_io_worker_results(&mut self, out: &mut PendingActions) {
        let completions = self.io_worker.drain_completions();
        if completions.is_empty() {
            return;
        }
        let mut thumbs_updated = false;
        let mut metadata_changed = false;

        for item in completions {
            match item {
                IoCompletion::ThumbDecoded(res) => {
                    let valid_ids: Vec<u64> = self
                        .controller
                        .shelf
                        .screenshots
                        .iter()
                        .map(|s| s.id)
                        .collect();
                    if self.thumb_tracker.apply_result(
                        res,
                        &valid_ids,
                        &mut self.controller.gallery_thumbs,
                        &mut self.controller.screenshot_rev,
                    ) {
                        thumbs_updated = true;
                    }
                }
                IoCompletion::CopyScreenshotReady(res) => {
                    if !self.copy_tracker.is_latest(res.request_id) {
                        continue;
                    }
                    match res.outcome {
                        CopyScreenshotOutcome::MissingFile => {
                            let msg = match self.controller.config.language {
                                UiLanguage::Zh => "截图文件不存在",
                                UiLanguage::En => "Screenshot file missing",
                            };
                            self.show_transient_notice("shot:copy:miss", "\u{E7BA}", msg, out);
                        }
                        CopyScreenshotOutcome::DecodeFailed => {
                            let msg = match self.controller.config.language {
                                UiLanguage::Zh => "无法读取截图图片",
                                UiLanguage::En => "Failed to decode screenshot",
                            };
                            self.show_transient_notice("shot:copy:err", "\u{E7BA}", msg, out);
                        }
                        CopyScreenshotOutcome::Ready {
                            width,
                            height,
                            bgra,
                            png_bytes,
                        } => {
                            if copy_image_to_clipboard(
                                Some(self.hwnd),
                                width,
                                height,
                                &bgra,
                                &png_bytes,
                            )
                            .is_ok()
                            {
                                let seq = clipboard::win32::clipboard_sequence_number();
                                self.controller.shelf.record_self_write_sequence(seq);
                                let rm = self.controller.reduced_motion;
                                self.controller
                                    .animator
                                    .trigger_absorption(Rgba::rgb(0x10, 0xE8, 0x8A), rm);
                                let msg = match self.controller.config.language {
                                    UiLanguage::Zh => format!("已复制截图 {width}×{height}"),
                                    UiLanguage::En => format!("Copied screenshot {width}×{height}"),
                                };
                                self.show_transient_notice("shot:copy:ok", "\u{E8C8}", &msg, out);
                            }
                        }
                    }
                }
                IoCompletion::PngWriteFinished { path, ok } => {
                    if ok {
                        self.pending_pngs.remove(&path);
                    }
                }
                IoCompletion::FileMetadataProbed(updates) => {
                    for u in updates {
                        if self
                            .controller
                            .shelf
                            .apply_file_metadata(u.id, u.is_dir, u.size_bytes)
                        {
                            metadata_changed = true;
                        }
                    }
                }
            }
        }

        if metadata_changed {
            self.save_shelf_dpapi();
        }
        if (thumbs_updated || metadata_changed)
            && !self.controller.is_hidden
            && !self.controller.is_yielding_fullscreen
        {
            out.render_now = true;
        }
    }

    /// Right-clicking a File Shelf row or Screenshot Gallery card reveals the file in Explorer
    /// instead of toggling the quick-launch toolbar.
    fn handle_expanded_right_click(&mut self, xd: f64, yd: f64) -> bool {
        if self.controller.animator.visual_state() != IslandVisualState::Expanded {
            return false;
        }
        let body = self.controller.animator.body_rect();
        match self.controller.resolve_expanded_panel() {
            ExpandedPanel::ShelfFiles => {
                let range = self
                    .controller
                    .storage_pagers
                    .files
                    .visible_range(self.controller.shelf.files.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                for (idx, row) in layout.rows.iter().enumerate() {
                    if row.row.contains(xd, yd)
                        && let Some(entry) = self.controller.shelf.files.get(range.start + idx)
                    {
                        let _ = clipboard::win32::reveal_file_in_explorer(&entry.path);
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::Screenshots => {
                let range = self.controller.storage_pagers.screenshots.visible_range(
                    self.controller.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                );
                let layout = compute_screenshot_gallery_layout(body, range.len());
                for (idx, card) in layout.cards.iter().enumerate() {
                    if card.card.contains(xd, yd)
                        && let Some(entry) =
                            self.controller.shelf.screenshots.get(range.start + idx)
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
        let now_ms = self.now_ms();
        let renderer = &self.renderer;
        self.controller.handle_expanded_body_click(
            x_px,
            y_px,
            xd,
            yd,
            now_ms,
            unix_now_secs(),
            unix_now_ms(),
            out,
            |m, r| renderer.measure_pill_width(m, r),
        )
    }

    fn apply_settings_updates(&mut self, out: &mut PendingActions) {
        let updates = self.settings_host.poll_updates();
        let settings_open = self.settings_host.is_open();
        let now_ms = self.now_ms();
        let renderer = &self.renderer;
        self.controller.apply_settings_updates(
            updates,
            settings_open,
            now_ms,
            unix_now_secs(),
            unix_now_ms(),
            out,
            |m, r| renderer.measure_pill_width(m, r),
        );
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

    let worker = BackgroundWorker::spawn(hwnd, WM_WORKER_PROVIDERS, WM_WORKER_BACKDROP);
    let io_worker = IoWorker::spawn(hwnd, WM_WORKER_IO);

    let controller = IslandController::new(
        config,
        scheduler,
        clock,
        rolling_clock,
        animator,
        reduced_motion,
        shelf,
        media,
        power,
        side_alerts,
        agy,
    );

    let mut app_state = IslandAppState {
        hwnd,
        controller,
        config_path,
        config_read_only,
        worker,
        io_worker,
        privacy_slot: Arc::new(PrivacySnapshotSlot::new()),
        privacy_active_flag: Arc::new(AtomicBool::new(false)),
        privacy_watcher: None,
        thumb_tracker: ThumbDecodeTracker::new(),
        pending_pngs: PendingPngCache::new(),
        copy_tracker: CopyRequestTracker::new(),
        renderer,
        hotkeys,
        tray,
        drop_target,
        _fg_hook: fg_hook,
        start_instant: Instant::now(),
        last_frame: Instant::now(),
        clock_timer_active: false,
        contrast_timer_interval_ms: None,
        contrast_fast_mode: false,
        follow_cursor_timer_active: false,
        tracking_mouse_leave: false,
        leave_grace_active: false,
        active_monitor_device: monitor.device_name,
        window_rect_px: init_rect,
        last_effective_dpi: init_eff_dpi,
        last_region_shapes: Vec::new(),
        dpi,
        active_fly_in: None,
        pins: PinManager::new(),
        shelf_path,
        settings_host: SettingsWindowHost::new(),
        spectrum_timer_active: false,
        m4_poll_tick: 0,
    };

    let mut init_actions = PendingActions::default();
    app_state.queue_region_if_changed(&mut init_actions);
    app_state.sync_poll_timers(&mut init_actions);
    app_state.sync_shelf_expiry_timer(&mut init_actions);
    app_state.sync_privacy_watcher();
    app_state.request_full_background_poll(true);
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
            st.stop_privacy_watcher();
            st.worker.shutdown();
            st.io_worker.flush_and_shutdown();
            st.settings_host.close();
            st.controller.agy.stop();
            st.controller.media.stop();
            let exit_policy_changed = st.controller.shelf.apply_exit_policy(&st.controller.config);
            if st.controller.config.shelf_enabled || exit_policy_changed {
                st.save_shelf_dpapi_sync();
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
                if st.controller.is_capturing {
                    None
                } else {
                    let mut out = PendingActions::default();
                    st.controller.is_hidden = false;
                    st.controller.expanded_by_hover = false;
                    st.wake_from_dot_if_needed();
                    let target_w = st.compute_pill_target_width();
                    let rm = st.controller.reduced_motion;
                    st.controller.animator.set_visual_state(
                        IslandVisualState::Pill,
                        target_w,
                        false,
                        rm,
                    );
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
                if st.controller.is_capturing {
                    IslandHitRegion::Outside
                } else {
                    let (xd, yd) = st.screen_to_dip(x, y);
                    st.controller
                        .animator
                        .hit_test(xd, yd, st.controller.toolbar_ids.len())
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

                    if let Some((sx0, sy0)) = st.controller.pending_drag_start {
                        if (wparam.0 & (MK_LBUTTON.0 as usize)) == 0 {
                            st.controller.pending_drag_start = None;
                            st.controller.pending_drag_file = None;
                            st.controller.pending_click_action = None;
                            out.release_capture = true;
                        } else if (x - sx0).abs() >= 4 || (y - sy0).abs() >= 4 {
                            st.controller.pending_drag_start = None;
                            st.controller.pending_click_action = None;
                            out.release_capture = true;
                            if let Some(path) = st.controller.pending_drag_file.take() {
                                out.start_drag_file = Some(path);
                            }
                        }
                    }

                    let (xd, yd) = st.client_to_dip(x, y);
                    let hit =
                        st.controller
                            .animator
                            .hit_test(xd, yd, st.controller.toolbar_ids.len());
                    let new_tb_hover = match hit {
                        IslandHitRegion::ToolbarButton(i) => Some(i),
                        _ => None,
                    };
                    let tb_changed = new_tb_hover != st.controller.hovered_toolbar_idx;
                    st.controller.hovered_toolbar_idx = new_tb_hover;

                    if !st.controller.animator.is_hovering() {
                        let rm = st.controller.reduced_motion;
                        st.controller.animator.set_hovering(true, rm);
                        if st.controller.config.hover_auto_expand
                            && st.controller.animator.visual_state() == IslandVisualState::Pill
                        {
                            st.controller.expanded_by_hover = true;
                            if st.controller.resolve_expanded_panel() == ExpandedPanel::Screenshots
                            {
                                st.ensure_gallery_thumbs_loaded();
                            }
                            st.controller.sync_expanded_height();
                            st.controller.animator.set_visual_state(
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
                st.controller.pending_drag_start = None;
                st.controller.pending_drag_file = None;
                st.controller.pending_click_action = None;
            }
            LRESULT(0)
        }
        WM_LBUTTONDOWN => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    let rm = st.controller.reduced_motion;
                    let x = (lparam.0 & 0xFFFF) as i16 as i32;
                    let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                    let (xd, yd) = st.client_to_dip(x, y);
                    match st
                        .controller
                        .animator
                        .hit_test(xd, yd, st.controller.toolbar_ids.len())
                    {
                        IslandHitRegion::ToolbarButton(idx) => {
                            if let Some(id) = st.controller.toolbar_ids.get(idx).cloned() {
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
                            st.controller.expanded_by_hover = false;
                            let target_w = st.compute_pill_target_width();
                            st.controller.animator.set_visual_state(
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
                                    .controller
                                    .scheduler
                                    .peek_main()
                                    .is_some_and(|m| m.provider_id == "screenshot")
                                    && st.controller.active_panel == ExpandedPanel::Auto
                                    && st.controller.screenshot_drag_file.is_some();
                                if draggable_shot {
                                    st.controller.pending_drag_start = Some((x, y));
                                    st.controller.pending_drag_file =
                                        st.controller.screenshot_drag_file.clone();
                                    st.controller.pending_click_action =
                                        Some(PendingClickAction::ToggleExpand);
                                    out.set_capture = true;
                                } else {
                                    let next = match st.controller.animator.visual_state() {
                                        IslandVisualState::Expanded => IslandVisualState::Pill,
                                        _ => IslandVisualState::Expanded,
                                    };
                                    st.controller.expanded_by_hover = false;
                                    st.wake_from_dot_if_needed();
                                    if next == IslandVisualState::Expanded
                                        && st.controller.resolve_expanded_panel()
                                            == ExpandedPanel::Screenshots
                                    {
                                        st.ensure_gallery_thumbs_loaded();
                                    }
                                    let target_w = if next == IslandVisualState::Expanded {
                                        st.controller.sync_expanded_height();
                                        EXPANDED_DEFAULT_WIDTH_DIP
                                    } else {
                                        st.compute_pill_target_width()
                                    };
                                    st.controller
                                        .animator
                                        .set_visual_state(next, target_w, false, rm);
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
                    if st.controller.pending_drag_start.take().is_some() {
                        st.controller.pending_drag_file = None;
                        out.release_capture = true;
                        match st.controller.pending_click_action.take() {
                            Some(PendingClickAction::CopyScreenshot(path)) => {
                                st.copy_stored_screenshot_to_clipboard(&path, &mut out);
                            }
                            Some(PendingClickAction::OpenFile(path)) => {
                                let _ =
                                    clipboard::win32::open_file_in_shell(&path.to_string_lossy());
                            }
                            Some(PendingClickAction::ToggleExpand) | None => {
                                let rm = st.controller.reduced_motion;
                                let next = match st.controller.animator.visual_state() {
                                    IslandVisualState::Expanded => IslandVisualState::Pill,
                                    _ => IslandVisualState::Expanded,
                                };
                                st.controller.expanded_by_hover = false;
                                st.wake_from_dot_if_needed();
                                let target_w = if next == IslandVisualState::Expanded {
                                    st.controller.sync_expanded_height();
                                    EXPANDED_DEFAULT_WIDTH_DIP
                                } else {
                                    st.compute_pill_target_width()
                                };
                                st.controller
                                    .animator
                                    .set_visual_state(next, target_w, false, rm);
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
                        let next_open = !st.controller.animator.is_toolbar_open();
                        let rm = st.controller.reduced_motion;
                        st.controller.toolbar_ids = st.controller.compute_toolbar_ids();
                        st.controller.animator.set_toolbar_open(next_open, rm);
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
                    if st.controller.is_capturing {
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
        WM_WORKER_PROVIDERS => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.apply_worker_provider_results(&mut out);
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
        WM_WORKER_BACKDROP => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.apply_worker_backdrop_result(&mut out);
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
        WM_WORKER_IO => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.apply_io_worker_results(&mut out);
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
        WM_WORKER_PRIVACY => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    let mut out = PendingActions::default();
                    st.apply_worker_privacy_result(&mut out);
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
        WM_TIMER => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.controller.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        let rm = st.controller.reduced_motion;
                        match wparam.0 {
                            TIMER_CLOCK => {
                                st.refresh_clock(false, &mut out);
                                st.poll_m4_providers(&mut out);
                            }
                            TIMER_SPECTRUM => st.poll_media_spectrum_tick(&mut out),
                            TIMER_CONTRAST => st.sample_contrast(&mut out),
                            TIMER_LEAVE_GRACE => {
                                out.timers_to_kill.push(TIMER_LEAVE_GRACE);
                                st.leave_grace_active = false;
                                let still_inside = get_cursor_pos().is_some_and(|(sx, sy)| {
                                    let (xd, yd) = st.screen_to_dip(sx, sy);
                                    st.controller.animator.hit_test(
                                        xd,
                                        yd,
                                        st.controller.toolbar_ids.len(),
                                    ) != IslandHitRegion::Outside
                                });
                                if !still_inside {
                                    st.controller.hovered_toolbar_idx = None;
                                    st.controller.animator.set_hovering(false, rm);
                                    if st.controller.animator.is_toolbar_open() {
                                        st.controller.animator.set_toolbar_open(false, rm);
                                    }
                                    if st.controller.expanded_by_hover
                                        && st.controller.animator.visual_state()
                                            == IslandVisualState::Expanded
                                    {
                                        st.controller.expanded_by_hover = false;
                                        let target_w = st.compute_pill_target_width();
                                        st.controller.animator.set_visual_state(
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
                                if let Some(next_set) = st.controller.scheduler.expire_due(now_ms) {
                                    st.controller
                                        .animator
                                        .set_split_active(next_set.is_split(), rm);
                                    if st.controller.config.dot_mode
                                        && !next_set.is_split()
                                        && next_set.main().is_some_and(|m| m.provider_id == "clock")
                                        && st.controller.animator.visual_state()
                                            == IslandVisualState::Pill
                                    {
                                        st.controller.animator.set_visual_state(
                                            IslandVisualState::Dot,
                                            DOT_WIDTH,
                                            false,
                                            rm,
                                        );
                                    } else if st.controller.animator.visual_state()
                                        == IslandVisualState::Pill
                                    {
                                        let target_w = st.compute_pill_target_width();
                                        st.controller.animator.set_visual_state(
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
                                    let msg = match st.controller.config.language {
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
                                    st.controller.config.monitor_target,
                                    st.controller.config.target_monitor_device_name.as_deref(),
                                    get_cursor_pos(),
                                ) && target.device_name != st.active_monitor_device
                                {
                                    st.reposition_and_resize(&mut out, true);
                                }
                            }
                            TIMER_SHOT_COUNTDOWN => {
                                let now_ms = st.now_ms();
                                let st_ref = &mut *st;
                                let renderer = &st_ref.renderer;
                                st_ref.controller.tick_screenshot_countdown(
                                    now_ms,
                                    unix_now_secs(),
                                    unix_now_ms(),
                                    &mut out,
                                    |m, r| renderer.measure_pill_width(m, r),
                                );
                            }
                            TIMER_SHELF_EXPIRY => {
                                out.timers_to_kill.push(TIMER_SHELF_EXPIRY);
                                let st = &mut *st;
                                if st.controller.config.shelf_enabled
                                    && st
                                        .controller
                                        .shelf
                                        .prune_expired(&st.controller.config, unix_now_secs())
                                {
                                    st.controller.clamp_storage_pagers();
                                    st.save_shelf_dpapi();
                                    if !st.controller.is_hidden
                                        && !st.controller.is_yielding_fullscreen
                                    {
                                        st.notify_visual_change(&mut out);
                                    }
                                }
                                st.sync_shelf_expiry_timer(&mut out);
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
                st.controller.reduced_motion = is_reduced_motion_enabled();
            }
            LRESULT(0)
        }
        WM_DISPLAYCHANGE | WM_DPICHANGED => {
            let actions = {
                if let Ok(mut st) = host.state.try_borrow_mut() {
                    if st.controller.is_capturing {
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
                    if st.controller.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        match st.hotkeys.on_wm_hotkey(wparam.0 as i32) {
                            Some(HotkeyDispatch::Verified(kind, binding)) => {
                                if st.controller.config.get_hotkey(kind)
                                    != Some(binding.label.as_str())
                                {
                                    st.controller
                                        .config
                                        .set_hotkey(kind, Some(binding.label.clone()));
                                    st.save_config();
                                }
                                let msg = match st.controller.config.language {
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
                    if st.controller.is_capturing {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        if ev == WM_RBUTTONUP {
                            let pin_count = st.pins.active_count();
                            out.open_tray_menu = Some((
                                st.controller.config.clone(),
                                st.controller.is_hidden,
                                pin_count,
                            ));
                        } else if ev == WM_LBUTTONDBLCLK {
                            st.handle_hotkey(HotkeyKind::Settings, &mut out);
                        } else if ev == WM_LBUTTONDOWN {
                            st.controller.is_hidden = false;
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
                    if st.controller.is_capturing || !st.controller.config.shelf_enabled {
                        None
                    } else {
                        let mut out = PendingActions::default();
                        let rm = st.controller.reduced_motion;
                        if st.controller.pre_drop_state.is_none() {
                            st.controller.pre_drop_state =
                                Some(st.controller.animator.visual_state());
                        }
                        st.controller.animator.set_drop_hover(true, rm);
                        if st.controller.animator.visual_state() != IslandVisualState::Expanded {
                            st.controller.sync_expanded_height();
                            st.controller.animator.set_visual_state(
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
                    let rm = st.controller.reduced_motion;
                    st.controller.animator.set_drop_hover(false, rm);
                    if let Some(prev) = st.controller.pre_drop_state.take()
                        && prev != IslandVisualState::Expanded
                        && st.controller.animator.visual_state() == IslandVisualState::Expanded
                    {
                        let target_w = if prev == IslandVisualState::Dot {
                            DOT_WIDTH
                        } else {
                            st.compute_pill_target_width()
                        };
                        st.controller
                            .animator
                            .set_visual_state(prev, target_w, false, rm);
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
                    let rm = st.controller.reduced_motion;
                    st.controller.animator.set_drop_hover(false, rm);
                    st.controller.pre_drop_state = None;
                    let dropped = st
                        .drop_target
                        .as_ref()
                        .map(DropTargetHost::take_dropped_paths)
                        .unwrap_or_default();
                    if st.controller.config.shelf_enabled && !dropped.is_empty() {
                        let now_secs = unix_now_secs();
                        let pending_probes =
                            st.controller.shelf.push_files_deferred(&dropped, now_secs);
                        if !pending_probes.is_empty() {
                            st.io_worker.enqueue_file_metadata(
                                pending_probes
                                    .into_iter()
                                    .map(|(id, path)| FileMetadataRequest {
                                        id,
                                        path: PathBuf::from(path),
                                    })
                                    .collect(),
                            );
                            st.controller
                                .shelf
                                .prune_expired(&st.controller.config, now_secs);
                            st.controller
                                .storage_pagers
                                .reset_panel(StoragePanelKind::Files);
                            st.save_shelf_dpapi();
                            st.sync_shelf_expiry_timer(&mut out);
                            st.controller.active_panel = ExpandedPanel::ShelfFiles;
                            st.controller.expanded_by_hover = false;
                            st.wake_from_dot_if_needed();
                            st.controller.sync_expanded_height();
                            st.controller.animator.set_visual_state(
                                IslandVisualState::Expanded,
                                EXPANDED_DEFAULT_WIDTH_DIP,
                                false,
                                rm,
                            );
                            st.controller
                                .animator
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
                st.stop_privacy_watcher();
                st.worker.shutdown();
                st.io_worker.flush_and_shutdown();
                if st.controller.config.shelf_enabled {
                    st.save_shelf_dpapi_sync();
                }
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
