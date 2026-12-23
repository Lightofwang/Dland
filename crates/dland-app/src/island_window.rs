//! Native Win32 + DirectComposition Dynamic Island window and event loop (M1).

use std::path::PathBuf;
use std::time::Instant;

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::centering::{calculate_island_window_rect, select_target_monitor};
use dland_core::config::{AppConfig, SurfaceThemeMode, UiLanguage};
use dland_core::contrast::{ContrastHysteresisState, DEFAULT_DEBOUNCE_SAMPLES};
use dland_core::hotkey::HotkeyKind;
use dland_core::island_state::{
    DOT_WIDTH, IslandAnimator, IslandHitRegion, IslandVisualState, PILL_MIN_WIDTH,
    WINDOW_WIDTH_BASE,
};
use dland_core::rolling_clock::RollingClockState;
use dland_core::scheduler::ActivityScheduler;
use dland_core::toolbar::resolve_visible;
use dland_providers::IslandProvider;
use dland_providers::clock::{ClockProvider, sample_local_clock};
use dland_render::dcomp_backend::DCompRenderer;
use dland_render::{
    ExpandedClockView, IslandFrameState, RenderBackend, ThemePalette, ToolbarButtonState,
    ToolbarRenderState,
};
use dland_win32::Win32Error;
use dland_win32::autostart;
use dland_win32::backdrop::BackdropSampler;
use dland_win32::dpi::{enumerate_monitors, get_cursor_pos, get_dpi_for_window};
use dland_win32::fullscreen::{ForegroundEventHook, should_yield_to_fullscreen};
use dland_win32::hotkey::HotkeyManager;
use dland_win32::single_instance::activate_message_id;
use dland_win32::tray::{TrayCommand, TrayIconHost, WM_TRAYICON};
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::Graphics::Gdi::ScreenToClient;
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Input::KeyboardAndMouse::{TME_LEAVE, TRACKMOUSEEVENT, TrackMouseEvent};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GWLP_USERDATA, GetMessageW,
    GetWindowLongPtrW, GetWindowRect, HTCLIENT, HTTRANSPARENT, HWND_TOPMOST, IDC_ARROW, KillTimer,
    LoadCursorW, MSG, PostQuitMessage, RegisterClassExW, SW_HIDE, SW_SHOWNOACTIVATE,
    SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SetTimer, SetWindowLongPtrW, SetWindowPos, ShowWindow,
    TranslateMessage, WM_APP, WM_COMMAND, WM_DESTROY, WM_DISPLAYCHANGE, WM_DPICHANGED, WM_HOTKEY,
    WM_LBUTTONDOWN, WM_MOUSEMOVE, WM_NCHITTEST, WM_RBUTTONUP, WM_TIMER, WNDCLASSEXW,
    WS_EX_NOACTIVATE, WS_EX_NOREDIRECTIONBITMAP, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
};
use windows::core::w;

pub const ISLAND_WINDOW_CLASS: &str = "DLAND_ISLAND_WND";

const WM_MOUSELEAVE: u32 = 0x02A3;
const WM_FOREGROUND_CHANGED: u32 = WM_APP + 102;

const TIMER_ANIMATION: usize = 1;
const TIMER_CLOCK: usize = 2;
const TIMER_CONTRAST: usize = 3;
const TIMER_HOUSEKEEPING: usize = 4;
const TIMER_FOLLOW_CURSOR: usize = 5;

const ANIMATION_INTERVAL_MS: u32 = 8;
const CLOCK_INTERVAL_MS: u32 = 1_000;
const CONTRAST_INTERVAL_MS: u32 = 900;
const CONTRAST_FAST_INTERVAL_MS: u32 = 180;
const HOUSEKEEPING_INTERVAL_MS: u32 = 1_500;
const FOLLOW_CURSOR_INTERVAL_MS: u32 = 300;

struct IslandAppState {
    hwnd: HWND,
    config: AppConfig,
    config_path: Option<PathBuf>,
    scheduler: ActivityScheduler,
    clock: ClockProvider,
    rolling_clock: RollingClockState,
    animator: IslandAnimator,
    contrast: ContrastHysteresisState,
    backdrop: Option<BackdropSampler>,
    renderer: DCompRenderer,
    hotkeys: HotkeyManager,
    tray: Option<TrayIconHost>,
    _fg_hook: Option<ForegroundEventHook>,
    activate_msg: u32,
    start_instant: Instant,
    last_frame: Instant,
    anim_timer_active: bool,
    contrast_fast_mode: bool,
    tracking_mouse_leave: bool,
    is_hidden: bool,
    is_yielding_fullscreen: bool,
    hovered_toolbar_idx: Option<usize>,
    active_monitor_device: String,
    window_rect_px: dland_core::annotation::RectI32,
    dpi: u32,
    toolbar_ids: Vec<String>,
}

impl IslandAppState {
    fn now_ms(&self) -> u64 {
        self.start_instant.elapsed().as_millis() as u64
    }

    fn save_config(&self) {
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
                "power" => true,
                "agy_quota" => true,
                "shelf:clipboard" | "shelf:files" => self.config.shelf_enabled,
                _ => false,
            },
        )
    }

    fn toolbar_glyph(id: &str) -> &'static str {
        match id {
            "media" => "\u{E8D6}",
            "screenshot" => "\u{F406}",
            "weather" => "\u{E753}",
            "clock" => "\u{E823}",
            "power" => "\u{E83E}",
            "agy_quota" => "\u{E9D9}",
            "shelf:clipboard" => "\u{E8C8}",
            "shelf:files" => "\u{E8B7}",
            _ => "\u{E946}",
        }
    }

    fn refresh_clock(&mut self, force_render: bool) {
        let snap = sample_local_clock(self.config.language);
        let hm_changed = self.clock.snapshot().map(|s| s.hm.as_str()) != Some(snap.hm.as_str());
        let sec_changed = self.clock.snapshot().map(|s| s.second) != Some(snap.second);
        let expanded = self.animator.visual_state() == IslandVisualState::Expanded;

        self.rolling_clock.set_text(&snap.hm, false);
        self.clock.set_snapshot(snap);
        if let Some(act) = self.clock.peek() {
            let _ = self.scheduler.upsert("clock", act, self.now_ms());
        }

        if force_render || hm_changed || (expanded && sec_changed) {
            self.ensure_animation_timer();
            let _ = self.render_now();
        }
    }

    fn reposition_and_resize(&mut self) {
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
        self.active_monitor_device = monitor.device_name.clone();
        self.window_rect_px = rect;
        self.dpi = monitor.dpi_x;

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
        let _ = self
            .renderer
            .resize(rect.width as u32, rect.height as u32, self.dpi);
    }

    fn update_visibility(&mut self) {
        let should_show = !self.is_hidden && !self.is_yielding_fullscreen;
        if should_show {
            let _ = unsafe { ShowWindow(self.hwnd, SW_SHOWNOACTIVATE) };
            let _ = self.render_now();
        } else {
            self.stop_animation_timer();
            let _ = unsafe { ShowWindow(self.hwnd, SW_HIDE) };
        }
    }

    fn ensure_animation_timer(&mut self) {
        if !self.anim_timer_active && !self.is_hidden && !self.is_yielding_fullscreen {
            self.last_frame = Instant::now();
            unsafe {
                let _ = SetTimer(
                    Some(self.hwnd),
                    TIMER_ANIMATION,
                    ANIMATION_INTERVAL_MS,
                    None,
                );
            }
            self.anim_timer_active = true;
        }
    }

    fn stop_animation_timer(&mut self) {
        if self.anim_timer_active {
            unsafe {
                let _ = KillTimer(Some(self.hwnd), TIMER_ANIMATION);
            }
            self.anim_timer_active = false;
        }
    }

    fn render_now(&mut self) -> Result<(), dland_render::RenderError> {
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
                        let disabled = !matches!(id.as_str(), "clock" | "screenshot");
                        ToolbarButtonState {
                            rect,
                            glyph: Self::toolbar_glyph(id).to_string(),
                            hovered: self.hovered_toolbar_idx == Some(idx),
                            active: id == "clock"
                                && self.animator.visual_state() == IslandVisualState::Expanded,
                            disabled,
                        }
                    })
                    .collect(),
                scale: self.animator.toolbar_scale.current(),
                opacity: self.animator.toolbar_opacity.current(),
            });

        let expanded = self.animator.visual_state() == IslandVisualState::Expanded;
        let expanded_clock = if expanded {
            self.clock.snapshot().map(|s| ExpandedClockView {
                time_hms: s.hms.clone(),
                date_text: s.expanded_date.clone(),
                utc_offset: s.utc_offset.clone(),
                zone_name: s.zone_name.clone(),
            })
        } else {
            None
        };

        let frame = IslandFrameState {
            body_rect: self.animator.body_rect(),
            corner_radius: self.animator.corner_radius(),
            split_rect: self.animator.split_circle_rect(),
            split_scale: self.animator.split_scale.current(),
            toolbar,
            rolling_clock_chars: self.rolling_clock.chars().to_vec(),
            expanded_clock,
            palette: self.current_palette(),
            activities: self.scheduler.peek_set().clone(),
            expanded,
            dot_mode: self.animator.visual_state() == IslandVisualState::Dot,
            content_opacity: self.animator.content_opacity.current(),
            dpi_scale: (self.dpi as f64 / 96.0) * self.config.island_scale.factor(),
        };
        self.renderer.render_frame(&frame)
    }

    fn show_transient_notice(&mut self, id: &str, glyph: &str, title: &str) {
        let mut act = IslandActivity::new(id, "notice", title);
        act.priority = ActivityPriority::High;
        act.glyph = glyph.to_string();
        act.auto_dismiss_after_ms = Some(2_200);
        if self
            .scheduler
            .upsert("notice", act, self.now_ms())
            .is_some()
        {
            self.animator.set_split_active(true, false);
            self.ensure_animation_timer();
        }
    }

    fn handle_hotkey(&mut self, kind: HotkeyKind) {
        match kind {
            HotkeyKind::Expand => {
                let next = match self.animator.visual_state() {
                    IslandVisualState::Expanded => IslandVisualState::Pill,
                    _ => IslandVisualState::Expanded,
                };
                self.is_hidden = false;
                self.animator.set_visual_state(
                    next,
                    if next == IslandVisualState::Expanded {
                        420.0
                    } else {
                        220.0
                    },
                    false,
                    false,
                );
                self.update_visibility();
                self.ensure_animation_timer();
            }
            HotkeyKind::Dot => {
                self.config.dot_mode = !self.config.dot_mode;
                self.save_config();
                let next = if self.config.dot_mode {
                    IslandVisualState::Dot
                } else {
                    IslandVisualState::Pill
                };
                self.animator.set_visual_state(next, 220.0, false, false);
                self.ensure_animation_timer();
            }
            HotkeyKind::Hide => {
                self.is_hidden = !self.is_hidden;
                self.update_visibility();
            }
            HotkeyKind::Screenshot
            | HotkeyKind::ScreenshotRepeatLast
            | HotkeyKind::ScreenshotDelayed
            | HotkeyKind::ScreenshotPinClipboard => {
                let msg = match self.config.language {
                    UiLanguage::Zh => "截图模块将在 M2 接入",
                    UiLanguage::En => "Screenshot arrives in M2",
                };
                self.show_transient_notice("m2:shot", "\u{F406}", msg);
            }
            HotkeyKind::Settings => {
                let msg = match self.config.language {
                    UiLanguage::Zh => "WebView2 设置中心将在 M4 接入",
                    UiLanguage::En => "WebView2 Settings arrives in M4",
                };
                self.show_transient_notice("m4:settings", "\u{E713}", msg);
            }
            HotkeyKind::Clipboard | HotkeyKind::Files => {
                let msg = match self.config.language {
                    UiLanguage::Zh => "中转站面板将在 M4 接入",
                    UiLanguage::En => "Shelf panel arrives in M4",
                };
                self.show_transient_notice("m4:shelf", "\u{E8C8}", msg);
            }
        }
    }

    fn handle_tray_command(&mut self, cmd: TrayCommand) {
        match cmd {
            TrayCommand::Screenshot => self.handle_hotkey(HotkeyKind::Screenshot),
            TrayCommand::ToggleDotMode => self.handle_hotkey(HotkeyKind::Dot),
            TrayCommand::ToggleHoverExpand => {
                self.config.hover_auto_expand = !self.config.hover_auto_expand;
                self.save_config();
            }
            TrayCommand::ThemeAuto => {
                self.config.surface_theme = SurfaceThemeMode::Auto;
                self.save_config();
                let _ = self.render_now();
            }
            TrayCommand::ThemeDark => {
                self.config.surface_theme = SurfaceThemeMode::Dark;
                self.save_config();
                let _ = self.render_now();
            }
            TrayCommand::ThemeLight => {
                self.config.surface_theme = SurfaceThemeMode::Light;
                self.save_config();
                let _ = self.render_now();
            }
            TrayCommand::ToggleLanguage => {
                self.config.language = match self.config.language {
                    UiLanguage::Zh => UiLanguage::En,
                    UiLanguage::En => UiLanguage::Zh,
                };
                self.save_config();
                self.refresh_clock(true);
            }
            TrayCommand::ToggleHideIsland => {
                self.is_hidden = !self.is_hidden;
                self.update_visibility();
            }
            TrayCommand::OpenSettings => self.handle_hotkey(HotkeyKind::Settings),
            TrayCommand::ToggleAutoStart => {
                let next = !autostart::is_enabled();
                let _ = autostart::set_enabled(next);
            }
            TrayCommand::Exit => unsafe {
                let _ = DestroyWindow(self.hwnd);
            },
        }
    }

    fn screen_to_dip(&self, x_screen: i32, y_screen: i32) -> (f64, f64) {
        let mut pt = windows::Win32::Foundation::POINT {
            x: x_screen,
            y: y_screen,
        };
        let _ = unsafe { ScreenToClient(self.hwnd, &mut pt) };
        let scale = (self.dpi as f64 / 96.0) * self.config.island_scale.factor();
        if scale <= 0.0 {
            (pt.x as f64, pt.y as f64)
        } else {
            (pt.x as f64 / scale, pt.y as f64 / scale)
        }
    }

    fn client_to_dip(&self, x_client: i32, y_client: i32) -> (f64, f64) {
        let scale = (self.dpi as f64 / 96.0) * self.config.island_scale.factor();
        if scale <= 0.0 {
            (x_client as f64, y_client as f64)
        } else {
            (x_client as f64 / scale, y_client as f64 / scale)
        }
    }

    fn check_fullscreen(&mut self) {
        let next_yield =
            should_yield_to_fullscreen(self.hwnd, self.config.fullscreen_behavior, None);
        if next_yield != self.is_yielding_fullscreen {
            self.is_yielding_fullscreen = next_yield;
            self.update_visibility();
        } else if !self.is_hidden && !self.is_yielding_fullscreen {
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
    }

    fn sample_contrast(&mut self) {
        if self.config.surface_theme != SurfaceThemeMode::Auto
            || self.is_hidden
            || self.is_yielding_fullscreen
        {
            return;
        }
        let Some(sampler) = &mut self.backdrop else {
            return;
        };
        let monitors = enumerate_monitors();
        let Some(monitor) = monitors
            .iter()
            .find(|m| m.device_name == self.active_monitor_device)
            .or_else(|| monitors.first())
        else {
            return;
        };

        let mut wr = windows::Win32::Foundation::RECT::default();
        if unsafe { GetWindowRect(self.hwnd, &mut wr) }.is_err() {
            return;
        }
        let body = self.animator.body_rect();
        let scale = (self.dpi as f64 / 96.0) * self.config.island_scale.factor();
        let island_px = dland_core::annotation::RectI32::new(
            wr.left + (body.left * scale).round() as i32,
            wr.top + (body.top * scale).round() as i32,
            (body.width() * scale).round() as i32,
            (body.height() * scale).round() as i32,
        );

        let before = self.contrast.is_light_surface();
        if let Some(luma) = sampler.sample_luminance(island_px, monitor.monitor_rect) {
            let after = self.contrast.update(luma);
            let want_fast = self.contrast.has_pending_flip();
            if want_fast != self.contrast_fast_mode {
                self.contrast_fast_mode = want_fast;
                unsafe {
                    let _ = SetTimer(
                        Some(self.hwnd),
                        TIMER_CONTRAST,
                        if want_fast {
                            CONTRAST_FAST_INTERVAL_MS
                        } else {
                            CONTRAST_INTERVAL_MS
                        },
                        None,
                    );
                }
            }
            if after != before {
                let _ = self.render_now();
            }
        }
    }
}

pub fn run(config: AppConfig, config_path: Option<PathBuf>) -> Result<(), Win32Error> {
    let hinst = unsafe { GetModuleHandleW(None) }
        .map_err(|e| Win32Error::Api(format!("GetModuleHandleW: {e}")))?;
    let class_name = w!("DLAND_ISLAND_WND");

    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        lpfnWndProc: Some(wnd_proc),
        hInstance: hinst.into(),
        hCursor: unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default(),
        lpszClassName: class_name,
        ..Default::default()
    };
    let atom = unsafe { RegisterClassExW(&wc) };
    if atom == 0 {
        return Err(Win32Error::Api("RegisterClassExW failed".into()));
    }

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
        monitor_rect: dland_core::annotation::RectI32::new(0, 0, 1920, 1080),
        work_rect: dland_core::annotation::RectI32::new(0, 0, 1920, 1040),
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

    let dpi = get_dpi_for_window(hwnd);
    let renderer = DCompRenderer::new(hwnd, init_rect.width as u32, init_rect.height as u32, dpi)
        .map_err(|e| Win32Error::Api(format!("DCompRenderer::new: {e}")))?;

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
    let animator = IslandAnimator::new(
        init_state,
        if init_state == IslandVisualState::Dot {
            DOT_WIDTH
        } else {
            PILL_MIN_WIDTH
        },
    );

    let mut hotkeys = HotkeyManager::new();
    hotkeys.sync_from_config(hwnd, &config);

    let tray = TrayIconHost::new(hwnd, "DLAND").ok();
    let fg_hook = ForegroundEventHook::install(hwnd, WM_FOREGROUND_CHANGED);
    let activate_msg = activate_message_id();

    let mut state = Box::new(IslandAppState {
        hwnd,
        config,
        config_path,
        scheduler,
        clock,
        rolling_clock,
        animator,
        contrast: ContrastHysteresisState::new(DEFAULT_DEBOUNCE_SAMPLES, false),
        backdrop: BackdropSampler::new(),
        renderer,
        hotkeys,
        tray,
        _fg_hook: fg_hook,
        activate_msg,
        start_instant: Instant::now(),
        last_frame: Instant::now(),
        anim_timer_active: false,
        contrast_fast_mode: false,
        tracking_mouse_leave: false,
        is_hidden: false,
        is_yielding_fullscreen: false,
        hovered_toolbar_idx: None,
        active_monitor_device: monitor.device_name,
        window_rect_px: init_rect,
        dpi,
        toolbar_ids: Vec::new(),
    });
    state.toolbar_ids = state.compute_toolbar_ids();

    unsafe {
        SetWindowLongPtrW(
            hwnd,
            GWLP_USERDATA,
            (&mut *state as *mut IslandAppState) as isize,
        );
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        let _ = SetTimer(Some(hwnd), TIMER_CLOCK, CLOCK_INTERVAL_MS, None);
        let _ = SetTimer(Some(hwnd), TIMER_CONTRAST, CONTRAST_INTERVAL_MS, None);
        let _ = SetTimer(
            Some(hwnd),
            TIMER_HOUSEKEEPING,
            HOUSEKEEPING_INTERVAL_MS,
            None,
        );
        if state.config.monitor_target == dland_core::config::MonitorTargetMode::FollowCursor {
            let _ = SetTimer(
                Some(hwnd),
                TIMER_FOLLOW_CURSOR,
                FOLLOW_CURSOR_INTERVAL_MS,
                None,
            );
        }
    }
    let _ = state.render_now();

    let mut msg = MSG::default();
    while unsafe { GetMessageW(&mut msg, None, 0, 0) }.as_bool() {
        unsafe {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    state.hotkeys.unregister_all(hwnd);
    let _ = state.tray.take();
    unsafe { SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0) };
    let _ = state;
    Ok(())
}

unsafe extern "system" fn wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *mut IslandAppState;
    if ptr.is_null() {
        return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
    }
    let state = unsafe { &mut *ptr };

    if state.activate_msg != 0 && msg == state.activate_msg {
        state.is_hidden = false;
        state
            .animator
            .set_visual_state(IslandVisualState::Pill, 220.0, false, false);
        state.update_visibility();
        state.ensure_animation_timer();
        return LRESULT(0);
    }

    match msg {
        WM_NCHITTEST => {
            let x = (lparam.0 & 0xFFFF) as i16 as i32;
            let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
            let (xd, yd) = state.screen_to_dip(x, y);
            match state.animator.hit_test(xd, yd, state.toolbar_ids.len()) {
                IslandHitRegion::Outside => LRESULT(HTTRANSPARENT as isize),
                _ => LRESULT(HTCLIENT as isize),
            }
        }
        WM_MOUSEMOVE => {
            if !state.tracking_mouse_leave {
                let mut tme = TRACKMOUSEEVENT {
                    cbSize: std::mem::size_of::<TRACKMOUSEEVENT>() as u32,
                    dwFlags: TME_LEAVE,
                    hwndTrack: hwnd,
                    dwHoverTime: 0,
                };
                if unsafe { TrackMouseEvent(&mut tme) }.is_ok() {
                    state.tracking_mouse_leave = true;
                }
            }
            let x = (lparam.0 & 0xFFFF) as i16 as i32;
            let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
            let (xd, yd) = state.client_to_dip(x, y);
            let hit = state.animator.hit_test(xd, yd, state.toolbar_ids.len());
            let new_tb_hover = match hit {
                IslandHitRegion::ToolbarButton(i) => Some(i),
                _ => None,
            };
            let tb_changed = new_tb_hover != state.hovered_toolbar_idx;
            state.hovered_toolbar_idx = new_tb_hover;

            if !state.animator.is_hovering() {
                state.animator.set_hovering(true, false);
                if state.config.hover_auto_expand
                    && state.animator.visual_state() == IslandVisualState::Pill
                {
                    state.animator.set_visual_state(
                        IslandVisualState::Expanded,
                        420.0,
                        false,
                        false,
                    );
                }
                state.ensure_animation_timer();
            } else if tb_changed {
                let _ = state.render_now();
            }
            LRESULT(0)
        }
        WM_MOUSELEAVE => {
            state.tracking_mouse_leave = false;
            state.hovered_toolbar_idx = None;
            state.animator.set_hovering(false, false);
            if state.animator.is_toolbar_open() {
                state.animator.set_toolbar_open(false, false);
            }
            if state.config.hover_auto_expand
                && state.animator.visual_state() == IslandVisualState::Expanded
            {
                state
                    .animator
                    .set_visual_state(IslandVisualState::Pill, 220.0, false, false);
            }
            state.ensure_animation_timer();
            LRESULT(0)
        }
        WM_LBUTTONDOWN => {
            let x = (lparam.0 & 0xFFFF) as i16 as i32;
            let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
            let (xd, yd) = state.client_to_dip(x, y);
            match state.animator.hit_test(xd, yd, state.toolbar_ids.len()) {
                IslandHitRegion::ToolbarButton(idx) => {
                    if let Some(id) = state.toolbar_ids.get(idx).cloned() {
                        if id == "screenshot" {
                            state.handle_hotkey(HotkeyKind::Screenshot);
                        } else if id == "clock" {
                            let next =
                                if state.animator.visual_state() == IslandVisualState::Expanded {
                                    IslandVisualState::Pill
                                } else {
                                    IslandVisualState::Expanded
                                };
                            state.animator.set_visual_state(
                                next,
                                if next == IslandVisualState::Expanded {
                                    420.0
                                } else {
                                    220.0
                                },
                                false,
                                false,
                            );
                            state.ensure_animation_timer();
                        }
                    }
                }
                IslandHitRegion::DotSensor => {
                    state.config.dot_mode = false;
                    state.save_config();
                    state
                        .animator
                        .set_visual_state(IslandVisualState::Pill, 220.0, false, false);
                    state.ensure_animation_timer();
                }
                IslandHitRegion::Body | IslandHitRegion::SplitCircle => {
                    let next = match state.animator.visual_state() {
                        IslandVisualState::Expanded => IslandVisualState::Pill,
                        _ => IslandVisualState::Expanded,
                    };
                    state.animator.set_visual_state(
                        next,
                        if next == IslandVisualState::Expanded {
                            420.0
                        } else {
                            220.0
                        },
                        false,
                        false,
                    );
                    state.ensure_animation_timer();
                }
                IslandHitRegion::Outside => {}
            }
            LRESULT(0)
        }
        WM_RBUTTONUP => {
            let next_open = !state.animator.is_toolbar_open();
            state.toolbar_ids = state.compute_toolbar_ids();
            state.animator.set_toolbar_open(next_open, false);
            state.reposition_and_resize();
            state.ensure_animation_timer();
            LRESULT(0)
        }
        WM_TIMER => {
            match wparam.0 {
                TIMER_ANIMATION => {
                    let now = Instant::now();
                    let dt = now.duration_since(state.last_frame).as_secs_f64();
                    state.last_frame = now;
                    let a_busy = state.animator.tick(dt, false);
                    let c_busy = state.rolling_clock.update(dt, false);
                    let _ = state.render_now();
                    if !a_busy && !c_busy {
                        state.stop_animation_timer();
                        state.reposition_and_resize();
                    }
                }
                TIMER_CLOCK => state.refresh_clock(false),
                TIMER_CONTRAST => state.sample_contrast(),
                TIMER_HOUSEKEEPING => {
                    let now_ms = state.now_ms();
                    if let Some(next_set) = state.scheduler.expire_due(now_ms)
                        && !next_set.is_split()
                    {
                        state.animator.set_split_active(false, false);
                        state.ensure_animation_timer();
                    }
                    let _ = state.hotkeys.poll_verification_timeout(hwnd, now_ms);
                    state.check_fullscreen();
                }
                TIMER_FOLLOW_CURSOR => {
                    let monitors = enumerate_monitors();
                    if let Some(target) = select_target_monitor(
                        &monitors,
                        state.config.monitor_target,
                        state.config.target_monitor_device_name.as_deref(),
                        get_cursor_pos(),
                    ) && target.device_name != state.active_monitor_device
                    {
                        state.reposition_and_resize();
                        let _ = state.render_now();
                    }
                }
                _ => {}
            }
            LRESULT(0)
        }
        WM_FOREGROUND_CHANGED => {
            state.check_fullscreen();
            LRESULT(0)
        }
        WM_DISPLAYCHANGE | WM_DPICHANGED => {
            state.reposition_and_resize();
            let _ = state.render_now();
            LRESULT(0)
        }
        WM_HOTKEY => {
            if let Some(kind) = state.hotkeys.on_wm_hotkey(wparam.0 as i32) {
                state.handle_hotkey(kind);
            }
            LRESULT(0)
        }
        WM_TRAYICON => {
            let ev = (lparam.0 & 0xFFFF) as u32;
            if ev == WM_RBUTTONUP
                && let Some(tray) = &state.tray
            {
                tray.show_context_menu(
                    hwnd,
                    &state.config,
                    state.is_hidden,
                    autostart::is_enabled(),
                );
            } else if ev == WM_LBUTTONDOWN {
                state.is_hidden = false;
                state.update_visibility();
            }
            LRESULT(0)
        }
        WM_COMMAND => {
            let id = (wparam.0 & 0xFFFF) as u16;
            if let Some(cmd) = TrayCommand::from_id(id) {
                state.handle_tray_command(cmd);
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            let _ = unsafe { KillTimer(Some(hwnd), TIMER_ANIMATION) };
            let _ = unsafe { KillTimer(Some(hwnd), TIMER_CLOCK) };
            let _ = unsafe { KillTimer(Some(hwnd), TIMER_CONTRAST) };
            let _ = unsafe { KillTimer(Some(hwnd), TIMER_HOUSEKEEPING) };
            let _ = unsafe { KillTimer(Some(hwnd), TIMER_FOLLOW_CURSOR) };
            unsafe { PostQuitMessage(0) };
            LRESULT(0)
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
    }
}
