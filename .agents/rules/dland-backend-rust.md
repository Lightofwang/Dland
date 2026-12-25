---
trigger: glob
globs:
  - "crates/**/*.rs"
  - "Cargo.toml"
description: Rust, Win32, DirectComposition, and provider backend coding rules for DLAND.
---

# DLAND Backend (Rust / Win32 / Providers) Coding Rules

## 1. Crate Layering & Testability
- Keep pure domain logic, state machines, parsers, geometry, and layout math in `dland-core` or non-`#[cfg(windows)]` modules so `cargo test --workspace` exercises them on both Linux and Windows.
- Never depend on `windows` inside `dland-core`.
- Keep all Win32/COM/DXGI/Direct2D/WinHTTP code gated behind `#[cfg(windows)]` with clean cross-platform fallbacks or pure parsers alongside them.

## 2. Win32, COM & `windows 0.62` Safety
- Never `.unwrap()` or `.expect()` on Win32/COM/registry/file/network calls in runtime code; propagate `Result` or degrade gracefully.
- Wrap OS handles (`HINTERNET`, `HFONT`, `HDC`, `HBITMAP`, GDI objects, COM pointers) in RAII guards or explicit `teardown()` paths so zero handles leak on window destroy or error.
- Never call `FreeLibrary` on dynamically loaded DLLs that register async COM callbacks (e.g. `WebView2Loader.dll`); pin them once via `OnceLock`.
- When subclassing or storing `RefCell` state in `GWLP_USERDATA`, release the borrow BEFORE calling Win32 APIs that synchronously re-enter WndProc (`SetWindowPos`, `SendMessageW`, `DestroyWindow`).
- Respect `windows 0.62` typed newtypes (`FONT_CHARSET`, `HOT_KEY_MODIFIERS`, `WINDOW_STYLE`, etc.) and avoid raw fn-to-integer casts (cast via `as *const () as isize` if required by Win32 `GWLP_WNDPROC`).

## 3. Performance, Idle & Concurrency
- **0% idle CPU**: Never keep high-frequency timers or swapchain loops spinning when animations, rolling clock, spectrum, and fly-in overlays are settled.
- **Never block the UI thread**: All network calls (WinHTTP Open-Meteo, geocoding, IP geolocation, lyrics) and heavy I/O MUST run on named background threads and deliver results via non-blocking `mpsc::Receiver::try_recv()`.
- **Bounded retries & timeouts**: Every HTTP request must have explicit timeouts and response size caps; transient network failures must use short retry backoff (e.g. 60s) rather than locking out for 15+ minutes.
- **Atomic persistence**: Persist `config.json` and DPAPI `shelf.bin` via temp-file + sync + atomic rename. Never persist plaintext secrets, emails, or prompts.

## 4. Mandatory Verification Gate
Before considering any Rust backend change complete:
1. `cargo fmt --all -- --check` (zero formatting diffs).
2. `cargo test --workspace` (all tests pass, add unit tests for new parsers/state/migrations).
3. `cargo clippy --workspace --all-targets -- -D warnings` (zero warnings).
4. `cargo clippy --workspace --target x86_64-pc-windows-msvc -- -D warnings` (zero Windows compile/lint issues).
5. `cargo run -p dland-app -- --selftest`.
