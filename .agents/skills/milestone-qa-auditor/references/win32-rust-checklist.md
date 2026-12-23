# Win32 / Rust / Direct2D / Screenshot Audit Checklist

Use this checklist during **Step 2** of `milestone-qa-auditor` for native Windows Rust apps (Dynamic Island, overlays, screenshot/annotation tools).

## 1. Win32 Windowing & Memory Safety
- **Re-entrant `WndProc` aliasing (UB)**: Never hold a raw `&mut AppState` across synchronous Win32 calls that can re-enter `WndProc` or spin a nested modal loop (`TrackPopupMenuEx`, `DestroyWindow`, `SetWindowPos`, `ShowWindow`, `MessageBoxW`). Use `RefCell` and drop borrows before calling out, or defer via `PostMessageW`.
- **`GetMessageW` error loop**: Never loop on `.as_bool()` (which treats `-1` error as `true`). Break whenever the raw return value is `<= 0`.
- **Cross-process click-through**: `HTTRANSPARENT` inside `WM_NCHITTEST` **only** forwards hits within the **same thread**, not to other processes. On `WS_EX_NOREDIRECTIONBITMAP` overlays, require `SetWindowRgn` or dynamic `WS_EX_TRANSPARENT` toggling driven by input/cursor position so empty areas do not swallow clicks on windows underneath.
- **Hover / leave gap bridging**: Any transparent gap between a main body and a floating toolbar or split badge will trigger `WM_MOUSELEAVE` and prematurely close the UI. Verify hit-test bridges or polled geometric leave checks cover the gap.
- **Startup failure leaks**: If renderer/resource creation fails after `CreateWindowExW`, ensure `DestroyWindow(hwnd)` runs cleanly.

## 2. DPI, Scaling & Layout Consistency
- **Single source of scale truth**: Window size, Direct2D DPI/transform, `ScreenToClient`/`client_to_dip` hit-testing, and backdrop sampling rectangles must all apply the **same** `dpi_scale * scale_preset`. Flag any unused `dpi_scale` field.
- **Physical centering & edge clipping**: Check 100%, 150%, 200% DPI and `Compact`/`Large` presets for off-center rendering, clipped toolbars, or contrast sampling drifting inside the island's own body (causing self-feedback flicker).

## 3. Direct3D 11 / Direct2D 1.1 / DirectWrite / DirectComposition
- **`ResizeBuffers` re-render**: Verify window resizes (e.g., toolbar open/close, DPI change) immediately re-render after `ResizeBuffers`, and skip resizing when dimensions are unchanged.
- **Device-lost & `BeginDraw`/`EndDraw` pairing**: Never `?`-return between `BeginDraw()` and `EndDraw()`. Handle `D2DERR_RECREATE_TARGET`, `DXGI_ERROR_DEVICE_REMOVED`, and `DXGI_ERROR_DEVICE_RESET` with full device/swapchain recreation; do not silently discard render errors.
- **Clipping & text layout**: Ensure animated glyphs (rolling clock, morph transitions) clip cleanly to the body (`PushAxisAlignedClip` / `PushLayer`). Ensure text formats set `DWRITE_WORD_WRAPPING_NO_WRAP` and trimming where single-line, and measure CJK/English widths accurately instead of crude `chars * const`.
- **Transforms & resource caching**: Confirm animated properties (`toolbar.scale`, opacity) are actually applied during drawing. Cache reusable brushes instead of calling `CreateSolidColorBrush` per frame.
- **Windows 10 compatibility**: Never hardcode Windows 11-only fonts (`Segoe Fluent Icons`, `Segoe UI Variable Text`) without Windows 10 fallbacks (`Segoe MDL2 Assets`, `Segoe UI`).

## 4. Refresh Rate, Power & Idle CPU
- **True high refresh rate**: Flag plain `SetTimer(8ms)` if the milestone claims 120–240fps+ (Windows default 15.625ms tick caps it around ~64fps). Prefer waitable swapchain / vblank / high-resolution waitable timers and avoid stalling the UI thread on `Present(1, 0)`.
- **0% idle CPU**: Confirm animation timers stop when settled, contrast sampling stops on fixed `Dark`/`Light` themes, clock ticks don't restart animation timers or call `SetWindowPos` every second when nothing animates, and `FollowCursor` respects hidden/yielding state.
- **Reduced motion**: Check that `reduced_motion` is queried from OS preferences (`SPI_GETCLIENTAREAANIMATION`), never hardcoded to `false`.

## 5. Build, Packaging, Tray & System Integration
- **`build.rs` MSVC pitfalls**: Do not pass `Path::canonicalize()` (produces `\\?\` verbatim UNC paths that break MSVC `mt.exe` / `/MANIFESTINPUT:`). Scope linker args to `--bin <NAME>`. Verify `.ico` resource ID `1` is actually compiled and embedded.
- **Release CLI output**: With `windows_subsystem = "windows"`, verify `--version` / `--selftest` attach to the parent console (`AttachConsole(ATTACH_PARENT_PROCESS)`) if stdout output is expected.
- **GDI/Win32 handle leaks**: Audit every early return or `?` after `GetDC`, `CreateCompatibleDC`, `CreateDIBSection`, `OpenProcess`, or `CreateMutexW`.
- **Tray icon resilience**: Verify `RegisterWindowMessageW("TaskbarCreated")` re-adds the icon after `explorer.exe` restarts, tooltip strings are always null-terminated within `szTip` bounds, and hidden-window popup menus dismiss properly when clicking outside.
- **Global hotkeys**: Confirm `MOD_NOREPEAT` is set, live verification is actually **wired** (not dead code), verification consumes the keypress without triggering the action, overlapping verifications roll back cleanly, and state flags (`dot_mode`, `hover_auto_expand`) stay synced with config and UI.
- **Fullscreen detection**: Verify `QUNS_BUSY` does not hide for small non-fullscreen windows, check `WS_CAPTION` borderless cases, inspect `Error::code()` instead of `GetLastError()` after `windows-rs` returns `Err`, and ensure the app's own screenshot overlay is exempted even in `PresentationMode`.

## 6. Screenshot, HDR, IME & Clipboard (M2/M3+)
- **HDR tone mapping**: Verify scRGB pure SDR white (`linear_scrgb = sdr_white_nits / 80.0`, i.e., `x = 1.0`) maps to **~255** (`#FFFFFF`), not darkened gray (`#C1C1C1`).
- **Chinese IME in custom D2D windows**: Verify `WM_IME_STARTCOMPOSITION`, `WM_IME_COMPOSITION`, `WM_CHAR`, and `ImmSetCompositionWindow` keep candidate windows anchored to the text cursor.
- **Clipboard compatibility & echo**: Verify both `CF_DIBV5` and `PNG` are written when alpha matters, and own-write sequence/hash dedup prevents self-triggered loops.

## 7. Persistence, Security & CI Parity
- **Config corruption safety**: Never silently replace an unreadable/corrupted primary config with defaults without a read-only flag; otherwise the next toggle overwrites user data.
- **Legacy migration robustness**: Handle UTF-8 BOM, explicit JSON `null` collections, invalid/extreme numeric values, upper-limit truncation (`MAX_*`), and consistent enum defaults.
- **CI parity**: Confirm CI runs `clippy -D warnings` and binary smoke tests (`--selftest` / `--version`) on **Windows** runners, not only Linux.
