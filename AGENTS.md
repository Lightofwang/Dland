# AGENTS.md — DLAND Repository Guide

> Fast-index handbook for AI agents and contributors working on **DLAND** (pure Rust Windows 10/11 Dynamic Island + WeChat-grade Screenshot & Annotation suite). Read this file first instead of scanning the whole workspace.

## 1. Product Identity & Hard Scope Boundaries

- **Name**: `DLAND` (`DLAND.exe`, single-file native Windows executable ~1.3–1.5 MB, zero .NET / Electron runtime).
- **Retained core features**: Dynamic Island (D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition), WeChat-grade Screenshot & Annotation (DXGI Desktop Duplication + HDR tonemap + pin + OCR + privacy redact + beautify + scrolling stitch), Screenshot Gallery (recent screenshots), Clipboard Text History (DPAPI encrypted), Drag-and-Drop File Shelf (OLE `IDropTarget`), GSMTC Media + WASAPI 1024-pt FFT Spectrum + Online Lyrics (AMLL TTML / LRCLIB), Open-Meteo Live Weather, Power/Volume/Privacy/Network/USB/CapsLock monitors, Local Read-Only Antigravity (AGY) Quota/Context Monitor, On-Demand Settings Window (WebView2 + Native D2D fallback).
- **Permanently removed (NEVER re-introduce)**: AirPods BLE/ear detection, Rrhar'il rose stained-glass interlude, SEP plugin system (`PluginsHotkey`, `plugins` toolbar item).
- **Privacy defaults**: `weather_enabled = false`, `lyrics_enabled = false`; clipboard/shelf encrypted with Windows DPAPI; AGY monitor is strictly local read-only and never stores emails or prompts.

## 2. Workspace Crate Map (Fast Lookup)

| Crate | Purpose | Key Files |
| :--- | :--- | :--- |
| `crates/dland-core` | Pure cross-platform state, math, parsers, config (no Win32 deps; all unit tests run on Linux & Windows) | `config.rs` (`AppConfig`, defaults, legacy migration), `hotkey.rs` (`HotkeyKind`, `HotkeyBinding::parse`, `default_hotkey_for`), `island_state.rs` (`IslandAnimator`, `IslandVisualState`, `toolbar_open`, hit-testing), `spring.rs` (snappy springs), `fly_in.rs` (S-curve fly-in), `scheduler.rs` (`ActivityScheduler`, `ActivitySet`), `toolbar.rs` (`DEFAULT_TOOLBAR_ORDER`), `weather.rs`, `lyrics.rs`, `agy.rs`, `annotation.rs`, `privacy_redact.rs` |
| `crates/dland-providers` | Data providers & OS adapters (Win32 gated via `#[cfg(windows)]`) | `clock.rs`, `media.rs` (GSMTC + WASAPI FFT + lyrics), `weather.rs` (Open-Meteo + multi-IP geo + Chinese geocoding), `clipboard.rs` (`ShelfStore`, text clipboard, file shelf, screenshot gallery, DPAPI), `http.rs` (WinHTTP), `power.rs`, `volume.rs`, `privacy.rs`, `network.rs`, `usb.rs`, `side_alerts.rs`, `agy_monitor.rs` |
| `crates/dland-render` | GPU rendering via Direct3D 11 + Direct2D 1.1 + DirectWrite + DirectComposition | `lib.rs` (`IslandFrameState`, panel view structs & pure layout math: `compute_screenshot_gallery_layout`, `compute_shelf_panel_layout`, `compute_media_controls_layout`), `dcomp_backend.rs` (`DCompRenderer`, `TextFormats` incl. `glyph` & `glyph_small`), `d2d_draw.rs` (all D2D drawing routines), `fly_in_overlay.rs` (fullscreen transparent GPU fly-in overlay) |
| `crates/dland-capture` | Screenshot capture, annotation engine, export, pin, OCR, scrolling | `lib.rs`, `export.rs` (PNG/JPEG/WebP/DIBV5), `beautify.rs`, `pin.rs`, `scrolling.rs`, `ocr.rs`, `overlay.rs` |
| `crates/dland-settings` | On-demand Settings window (Option B: 0 MB when closed) | `lib.rs` (typed JSON-RPC `SettingsRpcRequest` / `SettingsSideEffect` / `handle_rpc_with_effects`), `assets/settings.html` (WebView2 UI), `webview2_host.rs` (WebView2 COM host + standalone Native Direct2D fallback UI) |
| `crates/dland-win32` | Low-level Win32 helpers | `hotkey.rs` (`HotkeyManager`, `RegisterHotKey`, 6s verification), `tray.rs`, `fullscreen.rs`, `monitor.rs`, `autostart.rs`, `backdrop.rs`, `single_instance.rs` |
| `crates/dland-app` | Executable entrypoint & main Win32 event loop | `main.rs` (`--version`, `--selftest`, OLE init), `config_paths.rs`, `drop_target.rs` (OLE `IDropTarget`), `island_window.rs` (`IslandAppState`, `ExpandedPanel`, `effective_pill_activities`, WndProc, settings sync, screenshot/clipboard/file/weather wiring) |

## 3. Core Product UX Invariants

1. **Expand auto-opens toolbar**: Expanding the island (`IslandVisualState::Expanded`) automatically opens the bottom module toolbar (`toolbar_open = true`); collapsing back to `Pill`/`Dot` automatically closes it (`toolbar_open = false`). Window height grows immediately before animating so the toolbar is never clipped.
2. **Auto-switch to latest activity, fallback to Clock when empty**:
   - Screenshot finished → switch `active_panel = ExpandedPanel::Screenshots`, Pill & Expanded immediately show the latest screenshot.
   - Text copied → switch `active_panel = ExpandedPanel::ShelfClipboard`, Pill & Expanded immediately show the latest copied text.
   - Files dropped → switch `active_panel = ExpandedPanel::ShelfFiles`.
   - Music starts playing → switch `active_panel = ExpandedPanel::Media`.
   - If the active module is empty/inactive (no screenshots, no clipboard entries, no files, no active media) when in Pill mode, automatically display **Clock/Date (时间)** instead of an empty placeholder.
3. **Module separation (strict)**:
   - **Screenshot Gallery (`Screenshots`)**: displays stored screenshots (up to 3 visible cards, click to copy, drag out, pin/delete icons); **NO** "+ Capture" trigger button inside the gallery header (capture is triggered via global hotkey / tray menu).
   - **Clipboard History (`ShelfClipboard`)**: text-only copied items.
   - **File Shelf (`ShelfFiles`)**: manually dragged-in files/folders via OLE `IDropTarget`.
4. **Dual-UI Settings Parity**: Any setting added or changed MUST work in **both** `crates/dland-settings/assets/settings.html` (WebView2) AND `crates/dland-settings/src/webview2_host.rs` (standalone Native D2D fallback used by single-file `DLAND.exe`).
5. **Icon Font Rule**: All Segoe MDL2 Assets Private Use Area glyphs (`\u{E000}`–`\u{F8FF}`) MUST be drawn using a `"Segoe MDL2 Assets"` `IDWriteTextFormat` (`formats.glyph`, `formats.glyph_small`, or `formats.toolbar_glyph`) — NEVER `formats.badge` / `formats.subtitle` (`Segoe UI`), which renders tofu boxes (`□`).

## 4. Build, Test & Verification Commands

Run these before finishing any code change:

```bash
# 0. Rust formatting check (matches CI linux-check)
cargo fmt --all -- --check

# 1. Cross-platform unit tests (Linux host)
cargo test --workspace

# 2. Strict Linux Clippy
cargo clippy --workspace --all-targets -- -D warnings

# 3. Windows MSVC cross-check + strict Clippy (catches all #[cfg(windows)] errors locally!)
cargo clippy --workspace --target x86_64-pc-windows-msvc -- -D warnings

# 4. Smoke selftest
cargo run -p dland-app -- --selftest
```

## 5. Customizations in This Repo

- **Rules**: `.agents/rules/dland-ux-and-architecture.md`, `.agents/rules/dland-backend-rust.md`, `.agents/rules/dland-frontend-ui.md`
- **Skills**:
  - `.agents/skills/product-architect/SKILL.md` — Product Architect & gap reviewer before adding features.
  - `.agents/skills/milestone-qa-auditor/SKILL.md` — Adversarial QA release-gate auditor.
