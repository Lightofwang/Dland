---
trigger: glob
globs:
  - "crates/dland-render/**/*"
  - "crates/dland-settings/**/*"
  - "crates/dland-capture/src/overlay*"
description: Frontend UI coding rules for Direct2D/DirectWrite surfaces, Native D2D Settings, and WebView2 HTML/CSS/JS.
---

# DLAND Frontend (Direct2D / DirectWrite / WebView2 HTML) Coding Rules

## 1. Icon Fonts & Zero Tofu Boxes (`□`)
- **Mandatory font rule**: Every Segoe MDL2 Assets PUA glyph (`\u{E000}`–`\u{F8FF}`) in Direct2D MUST use a `"Segoe MDL2 Assets"` `IDWriteTextFormat` (`formats.glyph`, `formats.glyph_small`, `formats.toolbar_glyph`).
- **Forbidden**: NEVER pass `formats.badge`, `formats.subtitle`, `formats.caption`, or any `"Segoe UI"` format to draw `\u{E...}` icons—it renders missing-glyph squares (`□`).
- When adding a new icon button, verify its glyph codepoint exists in standard Windows 10/11 `Segoe MDL2 Assets` and fits comfortably inside its hit rect.

## 2. DIP Coordinates, Hit-Testing & Layout Single Source of Truth
- All layout geometry for interactive panels MUST live in pure functions in `crates/dland-render/src/lib.rs` (e.g. `compute_screenshot_gallery_layout`, `compute_shelf_panel_layout`, `compute_media_controls_layout`) and be shared 1:1 between `d2d_draw.rs` (rendering) and `island_window.rs` (mouse hit-testing).
- Always convert physical mouse pixels to DIPs using the render target / effective scale before hit-testing, so 100% / 125% / 150% / 200% DPI displays stay pixel-exact.
- Keep unit tests in `dland-render` asserting all computed child rects stay strictly inside `body`.

## 3. Animation & Motion Quality
- Use spring physics from `dland-core::spring` (`IslandSpringPreset`) and S-curve easing (`dland-core::fly_in`)—avoid linear jumps or sluggish springs.
- Honor Windows `reduced_motion` (`is_reduced_motion_enabled()`) on every animation and spring transition.
- Keep expanded panel content fade synced cleanly with `content_opacity` and avoid clipping during size transitions.

## 4. Settings Dual-UI Parity (WebView2 + Native D2D Fallback)
- Standalone `DLAND.exe` runs the Native Direct2D Settings UI (`crates/dland-settings/src/webview2_host.rs`) when `WebView2Loader.dll` is absent, and WebView2 (`crates/dland-settings/assets/settings.html`) when present.
- **Every setting control, button, reset action, and toast MUST stay functionally identical across BOTH UIs** and route exclusively through `handle_rpc_with_effects` (`SettingsRpcRequest`).
- **Keyboard & IME hygiene**:
  - Hotkey inputs in HTML MUST be `readOnly` interactive `keydown`/`keyup` recorders calling `e.preventDefault()`, `e.stopPropagation()`, and `setHotkeyRecording(true/false)`—never plain editable `<input type="text">`.
  - Native D2D hotkey recording MUST call `SetFocus(hwnd)` on click, decode `VK_PROCESSKEY (0xE5)` via `MapVirtualKeyW` for Chinese IMEs, check `Ctrl`/`Alt`/`Shift`/`Win` + `KF_ALTDOWN`, and suppress trailing `WM_SYSKEYUP`/`WM_SYSCHAR`.
  - Free-text inputs in Native D2D that require Chinese IME (e.g. city name) MUST use a native Win32 child `EDIT` control rather than raw `WM_KEYDOWN` text assembly.
- **WebView2 HTML/JS security**: Never construct HTML with unescaped `innerHTML` from user config values; use DOM APIs (`createElement`, `textContent`, `value`). Keep the warm rice-paper aesthetic (`#F6F3EC` / `#EFEAE0` / `#FDFBF7` / `#07C160`).
