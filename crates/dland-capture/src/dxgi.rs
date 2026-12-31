//! DXGI Desktop Duplication primary screen capture (with FP16 scRGB HDR tone mapping
//! and per-output OS SDR white level query) plus leak-free GDI `BitBlt` fast path & fallback.

use std::sync::{Arc, Mutex};
use std::time::Instant;

use dland_core::annotation::RectI32;
use dland_core::centering::MonitorDescriptor;
use windows::Win32::Devices::Display::{
    DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
    DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL, DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
    DISPLAYCONFIG_DEVICE_INFO_HEADER, DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO,
    DISPLAYCONFIG_MODE_INFO, DISPLAYCONFIG_PATH_INFO, DISPLAYCONFIG_SDR_WHITE_LEVEL,
    DISPLAYCONFIG_SOURCE_DEVICE_NAME, DisplayConfigGetDeviceInfo, GetDisplayConfigBufferSizes,
    QDC_ONLY_ACTIVE_PATHS, QueryDisplayConfig,
};
use windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_UNKNOWN;
use windows::Win32::Graphics::Direct3D11::{
    D3D11_BOX, D3D11_CPU_ACCESS_READ, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_MAP_READ,
    D3D11_MAPPED_SUBRESOURCE, D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC, D3D11_USAGE_STAGING,
    D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext, ID3D11Texture2D,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709,
    DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020, DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM,
    DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_MODE_ROTATION_IDENTITY, DXGI_MODE_ROTATION_UNSPECIFIED,
};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, DXGI_ERROR_ACCESS_LOST, DXGI_ERROR_WAIT_TIMEOUT, DXGI_OUTDUPL_FRAME_INFO,
    IDXGIAdapter1, IDXGIFactory1, IDXGIOutput, IDXGIOutput1, IDXGIOutput5, IDXGIOutput6,
    IDXGIOutputDuplication,
};
use windows::Win32::Graphics::Gdi::{
    BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BitBlt, CAPTUREBLT, CreateCompatibleDC, CreateDIBSection,
    DIB_RGB_COLORS, DeleteDC, DeleteObject, GetDC, HBITMAP, HDC, HGDIOBJ, ReleaseDC, SRCCOPY,
    SelectObject,
};
use windows::core::Interface;

use crate::dxgi_core::{
    DEFAULT_SDR_WHITE_NITS, DISPLAY_CONFIG_CACHE_TTL, DisplayConfigCache, DisplayConfigSnapshot,
    MonitorCaptureRoute, MonitorHdrState, SurfacePixelFormat, collect_ordered_results,
    current_display_config_generation, decode_advanced_color_hdr_state,
    decode_sdr_white_level_nits, desktop_rect_from_ltrb, monitor_output_matches,
    select_monitor_capture_route, unpack_mapped_surface_to_bgra,
};
use crate::region_session::{
    AcquireOutcome, RegionCaptureOps, RegionCaptureSession, RegionCopyBox, RegionFrame,
    compute_clamped_region_box, is_region_contained_in_monitor,
};
use crate::{CaptureBackend, CaptureError, CapturedFrame};

static DISPLAY_CONFIG_CACHE: Mutex<DisplayConfigCache> = Mutex::new(DisplayConfigCache::new());

/// Returns a process-cached display configuration snapshot (per-monitor HDR status and SDR
/// white-level nits), refreshing automatically after `invalidate_display_config_cache()` or TTL
/// expiration.
fn cached_display_config_snapshot() -> Arc<DisplayConfigSnapshot> {
    let generation = current_display_config_generation();
    let now = Instant::now();
    let mut cache = DISPLAY_CONFIG_CACHE
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    cache.get_or_refresh(
        generation,
        now,
        DISPLAY_CONFIG_CACHE_TTL,
        query_display_config_snapshot,
    )
}

/// DXGI Desktop Duplication capture backend with SDR GDI fast path and automatic GDI fallback.
#[derive(Debug, Default)]
pub struct DxgiCaptureBackend {
    display_config: Arc<DisplayConfigSnapshot>,
}

impl DxgiCaptureBackend {
    pub fn new() -> Self {
        Self {
            display_config: cached_display_config_snapshot(),
        }
    }

    /// Captures every monitor descriptor in physical pixels concurrently, routing confirmed SDR
    /// monitors directly to the GDI `BitBlt` fast path and HDR/unknown monitors to DXGI Desktop
    /// Duplication (sharing a single `IDXGIFactory1` enumeration) with automatic GDI fallback.
    pub fn capture_all_monitors(
        &mut self,
        monitors: &[MonitorDescriptor],
    ) -> Result<Vec<CapturedFrame>, CaptureError> {
        if monitors.is_empty() {
            return Ok(Vec::new());
        }
        if monitors.len() == 1 {
            return Ok(vec![self.capture_monitor_descriptor(&monitors[0])?]);
        }

        let routes: Vec<(f32, MonitorCaptureRoute)> = monitors
            .iter()
            .map(|mon| {
                let sdr_nits = self.display_config.sdr_white_nits(&mon.device_name);
                let hdr_state = self.display_config.hdr_state(&mon.device_name);
                let route = select_monitor_capture_route(hdr_state, false);
                (sdr_nits, route)
            })
            .collect();

        // Only create IDXGIFactory1 and enumerate outputs once when at least one monitor needs DXGI.
        let enumerated_outputs = if routes
            .iter()
            .any(|(_, route)| *route == MonitorCaptureRoute::DxgiWithGdiFallback)
        {
            enumerate_dxgi_outputs_once().ok()
        } else {
            None
        };

        let mut jobs: Vec<MonitorCaptureJob<'_>> = Vec::with_capacity(monitors.len());
        for (idx, (mon, (sdr_nits, route))) in monitors.iter().zip(routes).enumerate() {
            let pre_mapped_dxgi = match (route, enumerated_outputs.as_deref()) {
                (MonitorCaptureRoute::DxgiWithGdiFallback, Some(outputs)) => {
                    match_enumerated_dxgi_output(outputs, mon.monitor_rect, Some(&mon.device_name))
                        .ok()
                }
                _ => None,
            };
            jobs.push(MonitorCaptureJob {
                idx,
                mon,
                sdr_nits,
                route,
                pre_mapped_dxgi,
            });
        }

        let mut jobs_iter = jobs.into_iter();
        let first_job = jobs_iter
            .next()
            .ok_or_else(|| CaptureError::Backend("no monitor capture jobs".into()))?;

        let indexed_results: Vec<(usize, Result<CapturedFrame, CaptureError>)> =
            std::thread::scope(|scope| {
                let mut handles = Vec::with_capacity(monitors.len().saturating_sub(1));
                for job in jobs_iter {
                    handles.push(scope.spawn(move || (job.idx, execute_monitor_capture_job(job))));
                }
                let first_res = (first_job.idx, execute_monitor_capture_job(first_job));

                let mut results = Vec::with_capacity(monitors.len());
                results.push(first_res);
                for handle in handles {
                    match handle.join() {
                        Ok(item) => results.push(item),
                        Err(_) => results.push((
                            usize::MAX,
                            Err(CaptureError::Backend(
                                "monitor capture worker thread panicked".into(),
                            )),
                        )),
                    }
                }
                results
            });

        collect_ordered_results(monitors.len(), indexed_results, |idx| {
            CaptureError::Backend(format!("missing capture result for monitor {idx}"))
        })
    }

    pub fn capture_monitor_descriptor(
        &mut self,
        mon: &MonitorDescriptor,
    ) -> Result<CapturedFrame, CaptureError> {
        let sdr_nits = self.display_config.sdr_white_nits(&mon.device_name);
        let hdr_state = self.display_config.hdr_state(&mon.device_name);
        let route = select_monitor_capture_route(hdr_state, false);
        let dpi_x = mon.dpi_x.max(48);
        let dpi_y = mon.dpi_y.max(48);

        if route == MonitorCaptureRoute::GdiFastPath {
            return capture_monitor_gdi(mon.monitor_rect, dpi_x, dpi_y);
        }

        if let Ok(mut frame) =
            capture_monitor_dxgi(mon.monitor_rect, Some(&mon.device_name), sdr_nits)
        {
            frame.dpi_x = dpi_x;
            frame.dpi_y = dpi_y;
            return Ok(frame);
        }
        capture_monitor_gdi(mon.monitor_rect, dpi_x, dpi_y)
    }
}

impl CaptureBackend for DxgiCaptureBackend {
    type Error = CaptureError;

    fn capture_monitor(&mut self, monitor_bounds: RectI32) -> Result<CapturedFrame, Self::Error> {
        if let Ok(frame) = capture_monitor_dxgi(monitor_bounds, None, DEFAULT_SDR_WHITE_NITS) {
            return Ok(frame);
        }
        capture_monitor_gdi(monitor_bounds, 96, 96)
    }
}

struct EnumeratedDxgiOutput {
    adapter: IDXGIAdapter1,
    output: IDXGIOutput,
    actual_bounds: RectI32,
    device_name: String,
    is_upright: bool,
}

struct SendDxgiTarget {
    adapter: IDXGIAdapter1,
    output: IDXGIOutput,
    actual_bounds: RectI32,
}

// SAFETY: DXGI adapters (`IDXGIAdapter1`) and outputs (`IDXGIOutput`) are free-threaded COM
// objects. Each `SendDxgiTarget` is moved exclusively into a single scoped worker thread, which
// creates its own thread-local `ID3D11Device`, `ID3D11DeviceContext`, and
// `IDXGIOutputDuplication` without sharing any non-thread-safe D3D11 context across threads.
unsafe impl Send for SendDxgiTarget {}

struct MonitorCaptureJob<'a> {
    idx: usize,
    mon: &'a MonitorDescriptor,
    sdr_nits: f32,
    route: MonitorCaptureRoute,
    pre_mapped_dxgi: Option<SendDxgiTarget>,
}

fn execute_monitor_capture_job(job: MonitorCaptureJob<'_>) -> Result<CapturedFrame, CaptureError> {
    let dpi_x = job.mon.dpi_x.max(48);
    let dpi_y = job.mon.dpi_y.max(48);

    if job.route == MonitorCaptureRoute::GdiFastPath {
        return capture_monitor_gdi(job.mon.monitor_rect, dpi_x, dpi_y);
    }

    if let Some(target) = job.pre_mapped_dxgi
        && let Ok(mut frame) = duplicate_output_frame(
            &target.adapter,
            &target.output,
            target.actual_bounds,
            job.sdr_nits,
        )
    {
        frame.dpi_x = dpi_x;
        frame.dpi_y = dpi_y;
        return Ok(frame);
    }

    capture_monitor_gdi(job.mon.monitor_rect, dpi_x, dpi_y)
}

/// Queries per-monitor Windows HDR status (`advancedColorEnabled`, cross-checked against
/// `IDXGIOutput6::GetDesc1` color space) and SDR-content brightness slider (in nits) in a single
/// DisplayConfig snapshot.
fn query_display_config_snapshot() -> DisplayConfigSnapshot {
    let mut snapshot = DisplayConfigSnapshot::new();
    let mut num_paths = 0u32;
    let mut num_modes = 0u32;
    if unsafe { GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &mut num_paths, &mut num_modes) }
        .0
        != 0
    {
        return snapshot;
    }
    let mut paths = vec![DISPLAYCONFIG_PATH_INFO::default(); num_paths as usize];
    let mut modes = vec![DISPLAYCONFIG_MODE_INFO::default(); num_modes as usize];
    if unsafe {
        QueryDisplayConfig(
            QDC_ONLY_ACTIVE_PATHS,
            &mut num_paths,
            paths.as_mut_ptr(),
            &mut num_modes,
            modes.as_mut_ptr(),
            None,
        )
    }
    .0 != 0
    {
        return snapshot;
    }

    for path in &paths[..num_paths as usize] {
        let mut src_name = DISPLAYCONFIG_SOURCE_DEVICE_NAME {
            header: DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size: std::mem::size_of::<DISPLAYCONFIG_SOURCE_DEVICE_NAME>() as u32,
                adapterId: path.sourceInfo.adapterId,
                id: path.sourceInfo.id,
            },
            ..Default::default()
        };
        if unsafe { DisplayConfigGetDeviceInfo(&mut src_name.header) } != 0 {
            continue;
        }
        let nul = src_name
            .viewGdiDeviceName
            .iter()
            .position(|&c| c == 0)
            .unwrap_or(src_name.viewGdiDeviceName.len());
        let gdi_name = String::from_utf16_lossy(&src_name.viewGdiDeviceName[..nul]);

        let mut sdr = DISPLAYCONFIG_SDR_WHITE_LEVEL {
            header: DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                size: std::mem::size_of::<DISPLAYCONFIG_SDR_WHITE_LEVEL>() as u32,
                adapterId: path.targetInfo.adapterId,
                id: path.targetInfo.id,
            },
            SDRWhiteLevel: 0,
        };
        let sdr_nits = if unsafe { DisplayConfigGetDeviceInfo(&mut sdr.header) } == 0 {
            decode_sdr_white_level_nits(sdr.SDRWhiteLevel)
        } else {
            None
        };

        let mut adv_color = DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO {
            header: DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                size: std::mem::size_of::<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>() as u32,
                adapterId: path.targetInfo.adapterId,
                id: path.targetInfo.id,
            },
            ..Default::default()
        };
        let hdr_state = if unsafe { DisplayConfigGetDeviceInfo(&mut adv_color.header) } == 0 {
            let raw_flags = unsafe { adv_color.Anonymous.value };
            decode_advanced_color_hdr_state(raw_flags)
        } else {
            MonitorHdrState::Unknown
        };

        snapshot.record_display_config_path(&gdi_name, sdr_nits, hdr_state);
    }

    // Cross-check HDR status against IDXGIOutput6::GetDesc1 color space when available so an
    // active HDR output is never misclassified as SDR.
    if let Ok(factory) = unsafe { CreateDXGIFactory1::<IDXGIFactory1>() } {
        let mut adapter_idx = 0u32;
        while let Ok(adapter) = unsafe { factory.EnumAdapters1(adapter_idx) } {
            adapter_idx += 1;
            let mut output_idx = 0u32;
            while let Ok(output) = unsafe { adapter.EnumOutputs(output_idx) } {
                output_idx += 1;
                let Ok(out6) = output.cast::<IDXGIOutput6>() else {
                    continue;
                };
                let Ok(desc1) = (unsafe { out6.GetDesc1() }) else {
                    continue;
                };
                let nul = desc1
                    .DeviceName
                    .iter()
                    .position(|&c| c == 0)
                    .unwrap_or(desc1.DeviceName.len());
                let out_name = String::from_utf16_lossy(&desc1.DeviceName[..nul]);
                let dxgi_hdr = if desc1.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020
                    || desc1.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709
                {
                    MonitorHdrState::Hdr
                } else if desc1.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709 {
                    MonitorHdrState::Sdr
                } else {
                    MonitorHdrState::Unknown
                };
                snapshot.reconcile_dxgi_output6_hdr_state(&out_name, dxgi_hdr);
            }
        }
    }

    snapshot
}

struct FrameGuard<'a>(&'a IDXGIOutputDuplication);

impl Drop for FrameGuard<'_> {
    fn drop(&mut self) {
        unsafe {
            let _ = self.0.ReleaseFrame();
        }
    }
}

struct MapGuard<'a> {
    ctx: &'a ID3D11DeviceContext,
    res: &'a ID3D11Texture2D,
}

impl Drop for MapGuard<'_> {
    fn drop(&mut self) {
        unsafe {
            self.ctx.Unmap(self.res, 0);
        }
    }
}

fn enumerate_dxgi_outputs_once() -> Result<Vec<EnumeratedDxgiOutput>, CaptureError> {
    let factory: IDXGIFactory1 = unsafe { CreateDXGIFactory1() }
        .map_err(|e| CaptureError::Backend(format!("CreateDXGIFactory1: {e}")))?;

    let mut outputs = Vec::new();
    let mut adapter_idx = 0u32;
    while let Ok(adapter) = unsafe { factory.EnumAdapters1(adapter_idx) } {
        adapter_idx += 1;
        let mut output_idx = 0u32;
        while let Ok(output) = unsafe { adapter.EnumOutputs(output_idx) } {
            output_idx += 1;
            let Ok(desc) = (unsafe { output.GetDesc() }) else {
                continue;
            };
            let nul = desc
                .DeviceName
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(desc.DeviceName.len());
            let device_name = String::from_utf16_lossy(&desc.DeviceName[..nul]);

            let actual_bounds = desktop_rect_from_ltrb(
                desc.DesktopCoordinates.left,
                desc.DesktopCoordinates.top,
                desc.DesktopCoordinates.right,
                desc.DesktopCoordinates.bottom,
            );
            let is_upright = matches!(
                desc.Rotation,
                DXGI_MODE_ROTATION_IDENTITY | DXGI_MODE_ROTATION_UNSPECIFIED
            );
            outputs.push(EnumeratedDxgiOutput {
                adapter: adapter.clone(),
                output,
                actual_bounds,
                device_name,
                is_upright,
            });
        }
    }
    Ok(outputs)
}

fn match_enumerated_dxgi_output(
    outputs: &[EnumeratedDxgiOutput],
    bounds: RectI32,
    device_name: Option<&str>,
) -> Result<SendDxgiTarget, CaptureError> {
    if bounds.width <= 0 || bounds.height <= 0 {
        return Err(CaptureError::Backend("non-positive monitor bounds".into()));
    }
    for out in outputs {
        if !monitor_output_matches(out.actual_bounds, &out.device_name, bounds, device_name) {
            continue;
        }
        // Rotated monitors deliver unrotated DXGI surfaces; fall back cleanly to upright GDI.
        if !out.is_upright {
            return Err(CaptureError::Backend(
                "rotated DXGI output falls back to GDI".into(),
            ));
        }
        return Ok(SendDxgiTarget {
            adapter: out.adapter.clone(),
            output: out.output.clone(),
            actual_bounds: out.actual_bounds,
        });
    }
    Err(CaptureError::Backend(
        "no matching DXGI output found for monitor".into(),
    ))
}

fn find_matching_dxgi_output(
    bounds: RectI32,
    device_name: Option<&str>,
) -> Result<(IDXGIAdapter1, IDXGIOutput, RectI32), CaptureError> {
    if bounds.width <= 0 || bounds.height <= 0 {
        return Err(CaptureError::Backend("non-positive monitor bounds".into()));
    }
    let outputs = enumerate_dxgi_outputs_once()?;
    let target = match_enumerated_dxgi_output(&outputs, bounds, device_name)?;
    Ok((target.adapter, target.output, target.actual_bounds))
}

fn create_duplication_for_output(
    adapter: &IDXGIAdapter1,
    output: &IDXGIOutput,
) -> Result<(ID3D11Device, ID3D11DeviceContext, IDXGIOutputDuplication), CaptureError> {
    let mut device: Option<ID3D11Device> = None;
    let mut context: Option<ID3D11DeviceContext> = None;
    unsafe {
        D3D11CreateDevice(
            adapter,
            D3D_DRIVER_TYPE_UNKNOWN,
            Default::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            None,
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            Some(&mut context),
        )
    }
    .map_err(|e| CaptureError::Backend(format!("D3D11CreateDevice: {e}")))?;
    let device = device.ok_or_else(|| CaptureError::Backend("null D3D11 device".into()))?;
    let context = context.ok_or_else(|| CaptureError::Backend("null D3D11 context".into()))?;

    // Prefer IDXGIOutput5::DuplicateOutput1 so HDR monitors deliver linear scRGB FP16 surfaces.
    let dupl: IDXGIOutputDuplication = if let Ok(out5) = output.cast::<IDXGIOutput5>() {
        let formats = [DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_B8G8R8A8_UNORM];
        unsafe { out5.DuplicateOutput1(&device, 0, &formats) }.or_else(|_| {
            let out1: IDXGIOutput1 = output
                .cast()
                .map_err(|e| CaptureError::Backend(format!("cast IDXGIOutput1: {e}")))?;
            unsafe { out1.DuplicateOutput(&device) }
                .map_err(|e| CaptureError::Backend(format!("DuplicateOutput: {e}")))
        })?
    } else {
        let out1: IDXGIOutput1 = output
            .cast()
            .map_err(|e| CaptureError::Backend(format!("cast IDXGIOutput1: {e}")))?;
        unsafe { out1.DuplicateOutput(&device) }
            .map_err(|e| CaptureError::Backend(format!("DuplicateOutput: {e}")))?
    };

    let dupl_desc = unsafe { dupl.GetDesc() };
    if !matches!(
        dupl_desc.Rotation,
        DXGI_MODE_ROTATION_IDENTITY | DXGI_MODE_ROTATION_UNSPECIFIED
    ) {
        return Err(CaptureError::Backend(
            "rotated DXGI duplication falls back to GDI".into(),
        ));
    }

    Ok((device, context, dupl))
}

fn convert_mapped_surface_to_bgra(
    src_slice: &[u8],
    width: u32,
    height: u32,
    row_pitch: usize,
    format: DXGI_FORMAT,
    sdr_white_nits: f32,
) -> Result<(Vec<u8>, bool), CaptureError> {
    let pixel_format = if format == DXGI_FORMAT_R16G16B16A16_FLOAT {
        SurfacePixelFormat::Rgba16Float
    } else if format == DXGI_FORMAT_B8G8R8A8_UNORM {
        SurfacePixelFormat::Bgra8Unorm
    } else {
        return Err(CaptureError::Backend(format!(
            "unsupported DXGI surface format: {format:?}"
        )));
    };
    unpack_mapped_surface_to_bgra(
        src_slice,
        width,
        height,
        row_pitch,
        pixel_format,
        sdr_white_nits,
    )
}

fn capture_monitor_dxgi(
    bounds: RectI32,
    device_name: Option<&str>,
    sdr_white_nits: f32,
) -> Result<CapturedFrame, CaptureError> {
    let (adapter, output, actual_bounds) = find_matching_dxgi_output(bounds, device_name)?;
    duplicate_output_frame(&adapter, &output, actual_bounds, sdr_white_nits)
}

fn duplicate_output_frame(
    adapter: &IDXGIAdapter1,
    output: &IDXGIOutput,
    bounds: RectI32,
    sdr_white_nits: f32,
) -> Result<CapturedFrame, CaptureError> {
    let (device, context, dupl) = create_duplication_for_output(adapter, output)?;

    // DXGI routinely delivers an empty/cursor-only initial frame (`LastPresentTime == 0`)
    // immediately after duplication creation; release and retry until a real presented desktop
    // frame arrives, or return Err to fall back to GDI.
    let mut frame_info = DXGI_OUTDUPL_FRAME_INFO::default();
    let mut desktop_res = None;
    let mut acquired = false;
    for attempt in 0..6 {
        let timeout_ms = if attempt == 0 { 80 } else { 50 };
        match unsafe { dupl.AcquireNextFrame(timeout_ms, &mut frame_info, &mut desktop_res) } {
            Ok(()) => {
                if frame_info.LastPresentTime != 0 || frame_info.AccumulatedFrames > 0 {
                    acquired = true;
                    break;
                }
                desktop_res = None;
                unsafe {
                    let _ = dupl.ReleaseFrame();
                }
            }
            Err(e) if e.code() == DXGI_ERROR_WAIT_TIMEOUT => continue,
            Err(e) => return Err(CaptureError::Backend(format!("AcquireNextFrame: {e}"))),
        }
    }
    if !acquired {
        return Err(CaptureError::Backend(
            "AcquireNextFrame produced no presented desktop frame".into(),
        ));
    }
    let _frame_guard = FrameGuard(&dupl);

    let tex: ID3D11Texture2D = desktop_res
        .ok_or_else(|| CaptureError::Backend("null desktop resource".into()))?
        .cast()
        .map_err(|e| CaptureError::Backend(format!("cast ID3D11Texture2D: {e}")))?;

    let mut desc = D3D11_TEXTURE2D_DESC::default();
    unsafe { tex.GetDesc(&mut desc) };
    let width = desc.Width;
    let height = desc.Height;
    if width == 0 || height == 0 || width as i32 != bounds.width || height as i32 != bounds.height {
        return Err(CaptureError::Backend(
            "DXGI texture dimensions mismatch monitor bounds".into(),
        ));
    }

    let staging_desc = D3D11_TEXTURE2D_DESC {
        Width: width,
        Height: height,
        MipLevels: 1,
        ArraySize: 1,
        Format: desc.Format,
        SampleDesc: desc.SampleDesc,
        Usage: D3D11_USAGE_STAGING,
        BindFlags: 0,
        CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
        MiscFlags: 0,
    };
    let mut staging: Option<ID3D11Texture2D> = None;
    unsafe { device.CreateTexture2D(&staging_desc, None, Some(&mut staging)) }
        .map_err(|e| CaptureError::Backend(format!("CreateTexture2D(staging): {e}")))?;
    let staging = staging.ok_or_else(|| CaptureError::Backend("null staging texture".into()))?;

    unsafe { context.CopyResource(&staging, &tex) };

    let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
    unsafe { context.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped)) }
        .map_err(|e| CaptureError::Backend(format!("Map staging texture: {e}")))?;
    let _map_guard = MapGuard {
        ctx: &context,
        res: &staging,
    };

    let row_pitch = mapped.RowPitch as usize;
    let total_src_bytes = row_pitch
        .checked_mul(height as usize)
        .ok_or_else(|| CaptureError::Backend("DXGI staging buffer size overflow".into()))?;
    if mapped.pData.is_null() || total_src_bytes == 0 {
        return Err(CaptureError::Backend("null mapped DXGI buffer".into()));
    }
    let src_slice =
        unsafe { std::slice::from_raw_parts(mapped.pData as *const u8, total_src_bytes) };

    let (bgra, was_hdr_tonemapped) = convert_mapped_surface_to_bgra(
        src_slice,
        width,
        height,
        row_pitch,
        desc.Format,
        sdr_white_nits,
    )?;

    Ok(CapturedFrame {
        bounds_px: RectI32::new(bounds.x, bounds.y, width as i32, height as i32),
        dpi_x: 96,
        dpi_y: 96,
        bgra,
        was_hdr_tonemapped,
    })
}

struct RegionStagingTexture {
    texture: ID3D11Texture2D,
    width: u32,
    height: u32,
    format: DXGI_FORMAT,
}

struct ActiveDxgiRegionSession {
    _adapter: IDXGIAdapter1,
    _output: IDXGIOutput,
    device: ID3D11Device,
    context: ID3D11DeviceContext,
    dupl: IDXGIOutputDuplication,
    monitor_bounds: RectI32,
    copy_box: RegionCopyBox,
    staging: Option<RegionStagingTexture>,
}

struct Win32DxgiRegionOps {
    region: RectI32,
    monitor: Option<MonitorDescriptor>,
    sdr_white_nits: f32,
    active: Option<ActiveDxgiRegionSession>,
}

impl RegionCaptureOps for Win32DxgiRegionOps {
    fn init_session(&mut self) -> bool {
        self.active = None;
        let Some(mon) = self.monitor.as_ref() else {
            return false;
        };
        if self.region.width <= 0
            || self.region.height <= 0
            || !is_region_contained_in_monitor(mon.monitor_rect, self.region)
        {
            return false;
        }
        let Ok((adapter, output, actual_bounds)) =
            find_matching_dxgi_output(mon.monitor_rect, Some(&mon.device_name))
        else {
            return false;
        };
        if !is_region_contained_in_monitor(actual_bounds, self.region) {
            return false;
        }
        let Some(copy_box) = compute_clamped_region_box(
            actual_bounds,
            self.region,
            actual_bounds.width as u32,
            actual_bounds.height as u32,
        ) else {
            return false;
        };
        if copy_box.width() != self.region.width as u32
            || copy_box.height() != self.region.height as u32
        {
            return false;
        }
        let Ok((device, context, dupl)) = create_duplication_for_output(&adapter, &output) else {
            return false;
        };

        self.active = Some(ActiveDxgiRegionSession {
            _adapter: adapter,
            _output: output,
            device,
            context,
            dupl,
            monitor_bounds: actual_bounds,
            copy_box,
            staging: None,
        });
        true
    }

    fn reset_session(&mut self) {
        self.active = None;
    }

    fn acquire_frame(&mut self, is_initial: bool) -> AcquireOutcome {
        let Some(active) = self.active.as_mut() else {
            return AcquireOutcome::FallbackToGdi;
        };

        let mut frame_info = DXGI_OUTDUPL_FRAME_INFO::default();
        let mut desktop_res = None;
        let mut acquired = false;
        let max_attempts = if is_initial { 6 } else { 2 };
        for attempt in 0..max_attempts {
            let timeout_ms = if is_initial {
                if attempt == 0 { 80 } else { 50 }
            } else if attempt == 0 {
                40
            } else {
                25
            };
            match unsafe {
                active
                    .dupl
                    .AcquireNextFrame(timeout_ms, &mut frame_info, &mut desktop_res)
            } {
                Ok(()) => {
                    if frame_info.LastPresentTime != 0 || frame_info.AccumulatedFrames > 0 {
                        acquired = true;
                        break;
                    }
                    desktop_res = None;
                    unsafe {
                        let _ = active.dupl.ReleaseFrame();
                    }
                }
                Err(e) if e.code() == DXGI_ERROR_WAIT_TIMEOUT => continue,
                Err(e) if e.code() == DXGI_ERROR_ACCESS_LOST => return AcquireOutcome::AccessLost,
                Err(_) => return AcquireOutcome::FallbackToGdi,
            }
        }
        if !acquired {
            return AcquireOutcome::Timeout;
        }
        let _frame_guard = FrameGuard(&active.dupl);

        let Ok(tex) = desktop_res
            .ok_or(())
            .and_then(|res| res.cast::<ID3D11Texture2D>().map_err(|_| ()))
        else {
            return AcquireOutcome::FallbackToGdi;
        };

        let mut desc = D3D11_TEXTURE2D_DESC::default();
        unsafe { tex.GetDesc(&mut desc) };
        if desc.Format != DXGI_FORMAT_R16G16B16A16_FLOAT
            && desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM
        {
            return AcquireOutcome::FallbackToGdi;
        }

        // Re-clamp against the actual desktop surface dimensions so CopySubresourceRegion
        // can never read out of bounds even if display mode changed mid-session.
        let Some(clamped) =
            compute_clamped_region_box(active.monitor_bounds, self.region, desc.Width, desc.Height)
        else {
            return AcquireOutcome::FallbackToGdi;
        };
        let copy_w = clamped.width();
        let copy_h = clamped.height();
        if copy_w != self.region.width as u32 || copy_h != self.region.height as u32 {
            return AcquireOutcome::FallbackToGdi;
        }
        active.copy_box = clamped;

        let needs_new_staging = active
            .staging
            .as_ref()
            .is_none_or(|s| s.width != copy_w || s.height != copy_h || s.format != desc.Format);
        if needs_new_staging {
            let staging_desc = D3D11_TEXTURE2D_DESC {
                Width: copy_w,
                Height: copy_h,
                MipLevels: 1,
                ArraySize: 1,
                Format: desc.Format,
                SampleDesc: desc.SampleDesc,
                Usage: D3D11_USAGE_STAGING,
                BindFlags: 0,
                CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
                MiscFlags: 0,
            };
            let mut staging_tex: Option<ID3D11Texture2D> = None;
            if unsafe {
                active
                    .device
                    .CreateTexture2D(&staging_desc, None, Some(&mut staging_tex))
            }
            .is_err()
            {
                return AcquireOutcome::FallbackToGdi;
            }
            let Some(texture) = staging_tex else {
                return AcquireOutcome::FallbackToGdi;
            };
            active.staging = Some(RegionStagingTexture {
                texture,
                width: copy_w,
                height: copy_h,
                format: desc.Format,
            });
        }
        let Some(staging) = active.staging.as_ref() else {
            return AcquireOutcome::FallbackToGdi;
        };

        let src_box = D3D11_BOX {
            left: active.copy_box.left,
            top: active.copy_box.top,
            front: 0,
            right: active.copy_box.right,
            bottom: active.copy_box.bottom,
            back: 1,
        };
        unsafe {
            active.context.CopySubresourceRegion(
                &staging.texture,
                0,
                0,
                0,
                0,
                &tex,
                0,
                Some(&src_box),
            );
        }

        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        if unsafe {
            active
                .context
                .Map(&staging.texture, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
        }
        .is_err()
        {
            return AcquireOutcome::FallbackToGdi;
        }
        let _map_guard = MapGuard {
            ctx: &active.context,
            res: &staging.texture,
        };

        let row_pitch = mapped.RowPitch as usize;
        let Some(total_src_bytes) = row_pitch.checked_mul(copy_h as usize) else {
            return AcquireOutcome::FallbackToGdi;
        };
        if mapped.pData.is_null() || total_src_bytes == 0 {
            return AcquireOutcome::FallbackToGdi;
        }
        let src_slice =
            unsafe { std::slice::from_raw_parts(mapped.pData as *const u8, total_src_bytes) };

        let Ok((bgra, was_hdr_tonemapped)) = convert_mapped_surface_to_bgra(
            src_slice,
            copy_w,
            copy_h,
            row_pitch,
            desc.Format,
            self.sdr_white_nits,
        ) else {
            return AcquireOutcome::FallbackToGdi;
        };

        AcquireOutcome::Frame(RegionFrame {
            width: copy_w,
            height: copy_h,
            bgra,
            was_hdr_tonemapped,
        })
    }

    fn capture_gdi(&mut self) -> Result<RegionFrame, CaptureError> {
        let (dpi_x, dpi_y) = self
            .monitor
            .as_ref()
            .map_or((96, 96), |m| (m.dpi_x.max(48), m.dpi_y.max(48)));
        let gdi = capture_monitor_gdi(self.region, dpi_x, dpi_y)?;
        Ok(RegionFrame {
            width: gdi.bounds_px.width as u32,
            height: gdi.bounds_px.height as u32,
            bgra: gdi.bgra,
            was_hdr_tonemapped: gdi.was_hdr_tonemapped,
        })
    }
}

/// Stateful DXGI Desktop Duplication capturer for a fixed virtual-screen region.
///
/// Opens `IDXGIFactory1`, creates `ID3D11Device` / `ID3D11DeviceContext` /
/// `IDXGIOutputDuplication` once per scrolling session, lazily creates one region-sized
/// `D3D11_USAGE_STAGING` texture, copies only `region` via `CopySubresourceRegion`,
/// returns the cached previous frame on `DXGI_ERROR_WAIT_TIMEOUT`, rebuilds duplication
/// once on `DXGI_ERROR_ACCESS_LOST`, and falls back seamlessly to `capture_monitor_gdi`.
pub struct DxgiRegionCapturer {
    session: RegionCaptureSession<Win32DxgiRegionOps>,
}

impl DxgiRegionCapturer {
    /// Initializes a scrolling region capturer for `region` on `monitor` (if provided).
    pub fn new(monitor: Option<&MonitorDescriptor>, region: RectI32) -> Self {
        let sdr_white_nits = monitor
            .map(|mon| cached_display_config_snapshot().sdr_white_nits(&mon.device_name))
            .unwrap_or(DEFAULT_SDR_WHITE_NITS);
        let ops = Win32DxgiRegionOps {
            region,
            monitor: monitor.cloned(),
            sdr_white_nits,
            active: None,
        };
        Self {
            session: RegionCaptureSession::new(ops),
        }
    }

    /// Captures the next region frame, returning `(width, height, bgra, was_hdr_tonemapped)`.
    pub fn capture_step(&mut self) -> Result<(u32, u32, Vec<u8>, bool), CaptureError> {
        let frame = self.session.capture_step()?;
        Ok((
            frame.width,
            frame.height,
            frame.bgra,
            frame.was_hdr_tonemapped,
        ))
    }
}

struct ScreenDc(HDC);
impl Drop for ScreenDc {
    fn drop(&mut self) {
        unsafe {
            ReleaseDC(None, self.0);
        }
    }
}

struct MemDc(HDC);
impl Drop for MemDc {
    fn drop(&mut self) {
        unsafe {
            let _ = DeleteDC(self.0);
        }
    }
}

struct DibGuard {
    mem_dc: HDC,
    old_obj: HGDIOBJ,
    dib: HBITMAP,
}
impl Drop for DibGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = SelectObject(self.mem_dc, self.old_obj);
            let _ = DeleteObject(HGDIOBJ(self.dib.0));
        }
    }
}

/// Stateful GDI `BitBlt` capturer for a fixed virtual-screen region.
///
/// Acquires the screen `HDC`, one compatible memory `HDC`, and one top-down 32-bit DIB section
/// sized to `region.width × region.height` once on construction, then reuses them across repeated
/// `capture_frame` calls. All GDI handles are released deterministically in `Drop`.
pub struct GdiRegionCapturer {
    region: RectI32,
    dpi_x: u32,
    dpi_y: u32,
    bits_ptr: *const u8,
    byte_len: usize,
    // Field drop order is declaration order:
    // 1. Deselect and delete the DIB while `mem_dc` is still valid.
    // 2. Delete the compatible memory DC.
    // 3. Release the screen DC.
    _dib_guard: DibGuard,
    mem_dc: MemDc,
    screen_dc: ScreenDc,
}

impl GdiRegionCapturer {
    /// Allocates a screen DC, compatible memory DC, and top-down 32-bit DIB section for `region`.
    pub fn new(region: RectI32, dpi_x: u32, dpi_y: u32) -> Result<Self, CaptureError> {
        if region.width <= 0 || region.height <= 0 {
            return Err(CaptureError::Backend(
                "non-positive GDI capture rect".into(),
            ));
        }
        let w = region.width;
        let h = region.height;
        let byte_len = (w as usize)
            .checked_mul(h as usize)
            .and_then(|n| n.checked_mul(4))
            .ok_or_else(|| CaptureError::Backend("GDI buffer overflow".into()))?;

        let screen_dc_raw = unsafe { GetDC(None) };
        if screen_dc_raw.is_invalid() {
            return Err(CaptureError::Backend("GetDC(None) failed".into()));
        }
        let screen_dc = ScreenDc(screen_dc_raw);

        let mem_dc_raw = unsafe { CreateCompatibleDC(Some(screen_dc.0)) };
        if mem_dc_raw.is_invalid() {
            return Err(CaptureError::Backend("CreateCompatibleDC failed".into()));
        }
        let mem_dc = MemDc(mem_dc_raw);

        let bmi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: w,
                biHeight: -h, // top-down
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut bits_ptr: *mut core::ffi::c_void = std::ptr::null_mut();
        let dib = unsafe {
            CreateDIBSection(
                Some(screen_dc.0),
                &bmi,
                DIB_RGB_COLORS,
                &mut bits_ptr,
                None,
                0,
            )
        }
        .map_err(|e| CaptureError::Backend(format!("CreateDIBSection: {e}")))?;
        if bits_ptr.is_null() {
            unsafe {
                let _ = DeleteObject(HGDIOBJ(dib.0));
            }
            return Err(CaptureError::Backend(
                "CreateDIBSection returned null".into(),
            ));
        }

        let old_obj = unsafe { SelectObject(mem_dc.0, HGDIOBJ(dib.0)) };
        if old_obj.is_invalid() {
            unsafe {
                let _ = DeleteObject(HGDIOBJ(dib.0));
            }
            return Err(CaptureError::Backend("SelectObject failed".into()));
        }
        let dib_guard = DibGuard {
            mem_dc: mem_dc.0,
            old_obj,
            dib,
        };

        Ok(Self {
            region,
            dpi_x: dpi_x.max(48),
            dpi_y: dpi_y.max(48),
            bits_ptr: bits_ptr as *const u8,
            byte_len,
            _dib_guard: dib_guard,
            mem_dc,
            screen_dc,
        })
    }

    pub fn region(&self) -> RectI32 {
        self.region
    }

    /// Captures the configured virtual-screen region into the reused DIB section via `BitBlt`,
    /// returning tightly packed opaque BGRA8 pixels (`alpha == 255`).
    pub fn capture_frame(&mut self) -> Result<CapturedFrame, CaptureError> {
        unsafe {
            BitBlt(
                self.mem_dc.0,
                0,
                0,
                self.region.width,
                self.region.height,
                Some(self.screen_dc.0),
                self.region.x,
                self.region.y,
                SRCCOPY | CAPTUREBLT,
            )
        }
        .map_err(|e| CaptureError::Backend(format!("BitBlt: {e}")))?;

        let mut bgra = unsafe { std::slice::from_raw_parts(self.bits_ptr, self.byte_len).to_vec() };
        for px in bgra.as_chunks_mut::<4>().0 {
            px[3] = 255;
        }

        Ok(CapturedFrame {
            bounds_px: self.region,
            dpi_x: self.dpi_x,
            dpi_y: self.dpi_y,
            bgra,
            was_hdr_tonemapped: false,
        })
    }
}

/// Leak-free GDI `BitBlt` fallback capture (works under RDP, UAC, or hybrid-GPU sessions).
pub fn capture_monitor_gdi(
    bounds: RectI32,
    dpi_x: u32,
    dpi_y: u32,
) -> Result<CapturedFrame, CaptureError> {
    GdiRegionCapturer::new(bounds, dpi_x, dpi_y)?.capture_frame()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gdi_region_capturer_rejects_non_positive_bounds() {
        assert!(GdiRegionCapturer::new(RectI32::new(0, 0, 0, 100), 96, 96).is_err());
        assert!(GdiRegionCapturer::new(RectI32::new(0, 0, 100, -1), 96, 96).is_err());
    }

    #[test]
    fn gdi_region_capturer_reuses_dib_across_multiple_frames() {
        let region = RectI32::new(0, 0, 32, 32);
        let mut capturer = GdiRegionCapturer::new(region, 144, 144).expect("GDI init");
        assert_eq!(capturer.region(), region);

        for _ in 0..4 {
            let frame = capturer.capture_frame().expect("GDI BitBlt capture");
            assert_eq!(frame.bounds_px, region);
            assert_eq!(frame.dpi_x, 144);
            assert_eq!(frame.dpi_y, 144);
            assert!(!frame.was_hdr_tonemapped);
            assert_eq!(frame.bgra.len(), 32 * 32 * 4);
            assert!(frame.bgra.as_chunks::<4>().0.iter().all(|px| px[3] == 255));
        }
    }

    #[test]
    #[ignore = "requires an active interactive SDR Windows desktop to measure DXGI vs GDI latency"]
    fn benchmark_gdi_region_capturer_vs_dxgi_40_steps() {
        use std::time::Instant;

        let region = RectI32::new(100, 100, 640, 480);
        let steps = 40usize;

        let mut backend = DxgiCaptureBackend::new();
        let probe = backend
            .capture_monitor(RectI32::new(0, 0, 1920, 1080))
            .expect("probe primary monitor");
        if probe.was_hdr_tonemapped {
            eprintln!("Skipping SDR benchmark on HDR monitor");
            return;
        }

        let t0 = Instant::now();
        for _ in 0..steps {
            let full = backend
                .capture_monitor(probe.bounds_px)
                .expect("baseline DXGI capture");
            let _cropped = full.crop(region);
        }
        let dxgi_elapsed = t0.elapsed();

        let t1 = Instant::now();
        let mut gdi = GdiRegionCapturer::new(region, 96, 96).expect("GDI capturer init");
        for _ in 0..steps {
            let frame = gdi.capture_frame().expect("persistent GDI capture");
            assert!(!frame.was_hdr_tonemapped);
        }
        let gdi_elapsed = t1.elapsed();

        eprintln!(
            "40-step SDR capture benchmark: baseline DXGI={dxgi_elapsed:?} ({:?}/step), persistent GDI={gdi_elapsed:?} ({:?}/step)",
            dxgi_elapsed / steps as u32,
            gdi_elapsed / steps as u32
        );
        assert!(
            gdi_elapsed < dxgi_elapsed,
            "expected persistent GDI ({gdi_elapsed:?}) to beat per-step DXGI ({dxgi_elapsed:?})"
        );
    }
}
