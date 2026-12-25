---
trigger: always_on
description: DLAND product UX invariants, state-machine contracts, and scope boundaries.
---

# DLAND Product & UX Architecture Rules

## 1. Scope & Product Philosophy
- Keep `DLAND.exe` lean, native Rust, single-file, and ~0% CPU / low RAM at idle.
- Never re-introduce removed modules: AirPods, Rrhar'il rose stained-glass interlude, or SEP plugin system.
- Network features (`weather_enabled`, `lyrics_enabled`) remain strictly opt-in (off by default). AGY monitor remains local read-only with zero PII persistence.

## 2. Dynamic Island Visual State & Toolbar Coupling
- **Expand = Panel + Module Toolbar**: Transitioning to `IslandVisualState::Expanded` MUST automatically open `toolbar_open = true`. Collapsing from `Expanded` to `Pill` or `Dot` MUST close `toolbar_open = false`.
- **Zero-clip resize**: Whenever target window width or height grows (e.g. expanding with toolbar), resize the OS window immediately before/at the start of animation; only shrink the OS window once springs have settled.
- **Right-click behavior**: Right-clicking in `Pill` mode may still toggle the toolbar strip directly; right-clicking an expanded card triggers card-local context actions first if any.

## 3. Active Module Auto-Switch & Empty Fallback
- **Latest user action wins**:
  - Finishing a screenshot switches `active_panel` to `ExpandedPanel::Screenshots` and updates Pill/Expanded immediately.
  - Copying text switches `active_panel` to `ExpandedPanel::ShelfClipboard` and triggers the S-curve fly-in animation.
  - Dropping files via OLE `IDropTarget` switches `active_panel` to `ExpandedPanel::ShelfFiles`.
  - Starting media playback (stopped/paused → playing) switches `active_panel` to `ExpandedPanel::Media`.
- **Sticky when populated, Clock when empty**:
  - Collapsing from a populated module keeps the Pill displaying that module instead of snapping back to Date.
  - If the active module becomes empty or inactive (0 screenshots, 0 clipboard items, 0 files, or no active media session), Pill mode MUST automatically fall back to **Clock / Date (时间)** so the island never shows a stale empty label.
  - In `Expanded` mode, manually selected empty modules still render their helpful empty-state hint (e.g. shortcut reminder or drop hint).

## 4. Module Responsibility Purity
- **Screenshot Gallery (`Screenshots`)**: Storage viewer only (recent thumbnails, click to copy, drag to share, pin/delete, clear unpinned). Do NOT add a "+ Capture" trigger button inside the gallery header.
- **Clipboard History (`ShelfClipboard`)**: Stores copied text only (no dropped files or screenshot binaries).
- **File Shelf (`ShelfFiles`)**: Stores manually dragged-in files/folders only.

## 5. Hotkeys & Weather Expectations
- Ship conflict-free out-of-the-box default hotkeys for all `HotkeyKind::ALL` actions; seed them once for legacy all-`null` configs while preserving explicit user clears (`HotkeysInitialized`).
- Always suspend DLAND's own `RegisterHotKey` bindings while recording a new shortcut in Settings, and restore them on completion, cancel, focus loss, or window close.
- Always surface OS `RegisterHotKey` conflicts (occupied by another app) to the user via an Island notice.
- Weather uses real Open-Meteo APIs with multi-provider IP geolocation fallback and explicit fallback/error labeling—never fake data and never hide errors behind an eternal loading state.
