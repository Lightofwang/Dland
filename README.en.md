<div align="center">

<img src="site/apple-touch-icon.png" width="76" height="76" alt="Shima Sunset Bay icon" />

# Shima 島

**An MIT open-source Dynamic Island for Windows — with Antigravity (AGY) monitoring, native AirPods BLE popups & multi-source synced lyrics**

*画面の上に、静かに浮かぶ小さな島。 — a small island, floating quietly on your screen.*

<p>
  <a href="https://github.com/Miruku-H/Shima/releases/latest"><img src="https://img.shields.io/github/v/release/Miruku-H/Shima?style=flat-square&color=141413&labelColor=EFECE2&label=Shima" alt="Latest Release" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-141413?style=flat-square&labelColor=EFECE2" alt="MIT License" /></a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011%20(x64%20%C2%B7%20ARM64)-141413?style=flat-square&labelColor=EFECE2" alt="Windows 10/11 x64 ARM64" />
  <img src="https://img.shields.io/badge/.NET-10-141413?style=flat-square&labelColor=EFECE2" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Refresh-120fps%2B%20%C2%B7%20~0%25%20Idle-141413?style=flat-square&labelColor=EFECE2" alt="120fps+ ~0% Idle" />
  <img src="https://img.shields.io/badge/Privacy-100%25%20Local%20%C2%B7%20Zero%20Telemetry-141413?style=flat-square&labelColor=EFECE2" alt="Zero Telemetry" />
</p>

[Website & Live Demo](https://shima.miruku.tech/) · [中文官网](https://shima.miruku.tech/zh/) · [Download Latest](https://github.com/Miruku-H/Shima/releases/latest) · [中文 README](README.md) · [English README](README.en.md)

If Shima is useful to you, a ⭐ on GitHub means a lot and helps others find it.

An open-source evolution of [fttawa/IslandX](https://github.com/fttawa/IslandX) (MIT) · by Miruku

<br/>

<img src="docs/images/shima/readme-hero.png" width="900" alt="Shima adaptive light and dark desktop overview showing live bilingual lyrics, expanded music player, background music orb, and bottom view toolbar" />

</div>

---

Shima brings an **iOS-style fluid Dynamic Island** to the top center of your Windows desktop. At rest it sits as a quiet capsule; when music plays, your AirPods case opens, a file is dragged near, or your Antigravity (`agy`) AI Agent runs, it springs open with staggered physics-based motion. When idle, it detaches from rendering entirely — CPU usage sits at ~0%.

> [!NOTE]
> - **Lyrics & weather are off by default**: For privacy, live lyrics (multi-source engine querying AMLL TTML DB / `music.163.com` / LRCLIB with per-source toggles) and weather/rain forecasts never connect automatically. To enable lyrics on first run, **right-click the system tray icon → Settings → Music & Lyrics → enable Show live lyrics** (and **Features → Weather** for forecasts).
> - **Tune audio & lyric latency to your most comfortable timing**: Every player, pair of Bluetooth headphones, and listener feels sync slightly differently — open **Settings → Music & Lyrics** anytime to toggle adaptive calibration and independently drag the Speaker / Headphone offset sliders until lyrics land on your personal sweet spot (early → drag right, late → drag left).

## What's New in v1.5.1

- **Windows installer + portable build & Brotli compressed updates** — Introduces a bilingual current-user installer (`Shima-Setup.exe`, no admin required, Start Menu & Windows Apps uninstall integration, preserves settings by default) while keeping the standalone portable `Shima.exe`; in-app auto-updates now prefer Brotli-compressed `Shima.exe.br` (~70 MB) with dual SHA-256 verification and automatic raw `.exe` fallback
- **Plugin preview (development build)** — Enable the read-only Codex quota sample in Settings → Plugins, then enable the hidden Plugins entry under Features → Right-click toolbar layout. Right-click the island to open the card. Try four mock states under Manage or pin a value to the right. The sample is off by default and never connects to a network, accesses an account or runs an external program.
- **Instant Hover Auto-Expand, tray Hide Island switch & NetEase SMTC guide** — Adds an optional **Hover Auto-Expand** toggle in Settings → General (0ms expand on enter, 0ms collapse on leave), replaces tray shelf pills with a session-only **Hide Island** switch (0% idle CPU while hidden without quitting Shima), and adds an on-demand 3-step animated NetEase Cloud Music SMTC setup guide in Music & Lyrics
- **Lyric sync & audio-reactive stained-glass interludes** — Adds per-track lyric offset memory, stutter-guarded WASAPI pipeline latency calibration, playback-rate/sleep/seek timeline fixes, and inward audio-reactive ticks across all six stained-glass interlude designs (including the classic Cathedral Window). [Preview all six](https://shima.miruku.tech/#rose-showcase).
- **Power-aware efficiency & warm-cream Settings** — Suspends rendering across lock screen, display off, and fullscreen apps to keep 120fps+ motion with ~0% idle CPU, paired with the Sunset Bay icon, interactive day/night preview, accountless private feedback, and Ed25519-signed dual-route updates

## Highlights

- **Antigravity (AGY) quota & context monitor** — Dual 5-hour and 7-day quota pools with run-out estimates and custom short account aliases, plus zero-plugin native context window breakdown (8 token categories, ETA & external warning pill) and task checklist progress; parsed strictly read-only on-device, never uploads data or displays emails
- **Multi-source synced lyrics, volume control & background orb** — Single-master lyrics pipeline preferring **AMLL TTML DB**, seamlessly falling back to NetEase `yrc`/`ytlrc` and **LRCLIB** with MAD translation alignment and live source readout; built-in music volume slider & output switcher, automatic Bluetooth headphone latency calibration & auto-switch on newly connected headphones, **zero-alloc 120fps WASAPI spectrum smoothing**, detached 32×32 background music orb, and **classic Dot mode** (stays a slim 68×8 bar during music playback and expands on hover)
- **Native AirPods BLE cards** — Open-case popup, left/right/case three-part battery across 16 original AirPods / Beats icons, OS Bluetooth anti-crosstalk verification, in-ear auto-pause / 60s auto-resume, and silent startup
- **Full-island 120fps+ fluid form** — G3 continuous-curvature corners (squircle), staggered physics springs, full-island 120fps+ rendering, optically centered compact layout, rolling-digit clock, expanded clock with seconds & UTC time zone, seamless marquee; ~0% idle CPU
- **Real-time light / dark adaptive** — Senses the brightness behind the top of the screen in real time: dark island on light backgrounds, adaptive white island on dark ones
- **Productivity & system awareness** — DPAPI-encrypted clipboard history (left-click to paste back, right-click to copy, drag out to drop), temporary file shelf (5h default, customizable), separate 3-color camera / microphone / location privacy dots, Windows 11 24H2/25H2 one-click Energy Saver (`ForceOff` override below auto threshold), rain forecast bar chart, USB and network toasts, multi-monitor placement & 90% / 100% / 115% scaling
- **Secure & reliable** — Offline Ed25519-signed auto-updates with smart failover, in-app accountless private feedback in Settings, native Windows x64 / ARM64 build support, single instance with cross-process wake-up, atomic config persistence, configurable fullscreen game yield

## Gallery

These 2× screenshots come from Shima’s Windows UI. Tracks, lyrics, device status and quotas use sample data.

### Music, Live Lyrics & Background Orb

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-dark.png" width="420" alt="Expanded music player, dark island" /><br/>
      <sub>Expanded music player · dark island (volume &amp; output switch)</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-white.png" width="420" alt="Expanded music player, adaptive light island" /><br/>
      <sub>Expanded music player · adaptive light island</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-lyrics-dark.png" width="420" alt="Compact live bilingual lyrics" /><br/>
      <sub>Dark island · bilingual lyrics centered between cover and spectrum</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-lyrics-light.png" width="420" alt="Light island with bilingual lyrics and a six-band spectrum" /><br/>
      <sub>Light island · the same lyrics and spectrum</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/shima/music-orb-light.png" width="420" alt="Detached 32x32 background music orb" /><br/>
      <sub>Detached 32×32 background music orb · click to return</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-interlude-rose.png" width="360" alt="Interlude 12-petal stained-glass rose window" /><br/>
      <sub>Stained-glass interludes · Six designs that track playback</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-interlude-exit.png" width="420" alt="Prismatic unfurl transition from stained-glass interlude back to lyrics" /><br/>
      <sub>Prismatic unfurl transition back to lyrics · plus hidden music Easter eggs</sub>
    </td>
  </tr>
</table>

### Antigravity (AGY) Quota & Context Monitor

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-quota-dark.png" width="420" alt="Antigravity dual-pool quota card" /><br/>
      <sub>5h / 7d dual-pool quota · depletion ETA &amp; multi-account switch</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-context-dark.png" width="420" alt="AGY context window and task checklist, dark island" /><br/>
      <sub>Zero-plugin context breakdown &amp; tasks · dark island</sub>
    </td>
  </tr>
  <tr>
    <td align="center" colspan="2">
      <img src="docs/images/shima/agy-context-light.png" width="600" alt="AGY context window and task checklist, light island" /><br/>
      <sub>AGY context window &amp; tasks · adaptive light island</sub>
    </td>
  </tr>
</table>

### AirPods, Expanded Clock, Productivity & System Awareness

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/airpods-dark.png" width="420" alt="AirPods open-case three-column battery card" /><br/>
      <sub>Native AirPods BLE battery · 16 original icons</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/clock-expanded-dark.png" width="420" alt="Expanded clock with seconds and UTC time zone" /><br/>
      <sub>Expanded clock · seconds, date &amp; Windows UTC time zone</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/clipboard-white.png" width="420" alt="DPAPI-encrypted clipboard history" /><br/>
      <sub>Clipboard history · left-click paste / right-click copy / drag</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/files-shelf.png" width="420" alt="Temporary file shelf" /><br/>
      <sub>Temporary file shelf · drag-in stash with custom retention</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/battery-powersaver.png" width="420" alt="Battery and Windows 11 one-click Energy Saver" /><br/>
      <sub>Battery &amp; Windows 11 24H2/25H2 one-click Energy Saver</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/weather-chart.png" width="420" alt="Weather and rainfall forecast chart" /><br/>
      <sub>Weather &amp; short-term rainfall bar chart</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/privacy-dots.png" width="420" alt="Three-color separate privacy dots" /><br/>
      <sub>Separate camera / microphone / location privacy dots</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/capsule-white-dock.png" width="420" alt="Adaptive white capsule and bottom view toolbar" /><br/>
      <sub>Optically centered capsule &amp; right-click view toolbar</sub>
    </td>
  </tr>
</table>

### Warm-Cream Settings Center & Tray Menu

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-general-en.png" width="420" alt="Warm-cream Settings center, General tab" /><br/>
      <sub>General · interactive day/night preview &amp; Minimize header</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-music-en.png" width="420" alt="Warm-cream Settings center, Music and Lyrics tab" /><br/>
      <sub>Music &amp; Lyrics · AMLL / LRCLIB toggles &amp; timing guide</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-about-en.png" width="420" alt="Warm-cream Settings center, About and Feedback tab" /><br/>
      <sub>About Shima · Ed25519 updates &amp; accountless private feedback</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/tray-menu-en.png" width="230" alt="Warm-cream Tray Menu" /><br/>
      <sub>Warm-cream Tray Menu · version badge &amp; live EN / 中文 switch</sub>
    </td>
  </tr>
</table>

### Craft: G3 Continuous Corners & Staggered Springs

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/g3-corner-4x.png" width="420" alt="G3 continuous-curvature squircle vs circular arc diagram" /><br/>
      <sub>G3 septic-polynomial squircle · concentric artwork nesting</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/morph-expand.png" width="320" alt="Real WPF staggered spring expansion frames" /><br/>
      <sub>Staggered physics springs · width leads, height follows</sub>
    </td>
  </tr>
</table>

## How Shima Differs from Upstream IslandX

| Area | Upstream `fttawa/IslandX` | `Miruku-H/Shima` |
|---|---|---|
| Core motion & refresh | G3 corners, staggered springs, base providers | Preserved & upgraded to full-island 120fps+, power-aware suspension, cached layouts, and 120fps zero-alloc spectrum smoothing (~0% idle CPU) |
| Music & lyrics | Basic playback controls | AMLL / NetEase YRC / LRCLIB multi-source word-timed lyrics, WASAPI self-calibration, headphone latency adaptation, volume slider, output switcher & 32×32 background orb |
| Antigravity (AGY) | — | Built-in 5h / 7d dual-pool quota tracker, account aliases, plus zero-plugin native context window, alert pill &amp; task checklist progress (read-only local) |
| AirPods | Basic support | Native BLE 3-part battery, 16 original icons, OS Bluetooth anti-crosstalk gate, in-ear auto-pause & 60s auto-resume, silent startup |
| Appearance & Displays | Static theme | Real-time light/dark adaptation, optical centering, expanded UTC clock, multi-monitor placement, 90% / 100% / 115% scale, warm-cream bilingual Settings & Tray |
| Productivity, Privacy & Updates | Core cards | DPAPI-encrypted clipboard history, file shelf, accountless private feedback, opt-in online features, Ed25519-signed dual-route updates &amp; Windows ARM64 support |

## Getting started

Download the **Windows installer (`Shima-Setup.exe`)** or the **portable single-file build (`Shima.exe`)** from [Releases](../../releases) or the [official website](https://shima.miruku.tech/) — both share the same local settings and require no .NET runtime installation (Windows 10 1809+ / Windows 11 x64; source also supports native ARM64 builds).

To build from source you need the **.NET 10 SDK**:

```powershell
dotnet build Shima.slnx -c Release

# Self-test
dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release -- --selftest
dotnet run --project tools/PluginProbe/PluginProbe.csproj -c Release

# Pack a single-file build (x64 default; pass -Arch arm64 for Windows on ARM)
.\tools\pack.ps1

# Build installer Shima-Setup.exe, compressed update Shima.exe.br and checksums from dist\Shima.exe
$iscc = .\tools\get-inno.ps1 -Directory $env:TEMP\shima-inno
.\tools\pack-distribution.ps1 -Iscc $iscc
```

## Interactions

| Action | Behavior |
|---|---|
| Hover | The capsule breathes — or expands/collapses immediately when **Hover Auto-Expand** is enabled in Settings |
| Left-click | Expand / collapse the detail card |
| Right-click tray | Toggle Dot mode, appearance/language, or **Hide Island** (0% idle CPU temporary hide without quitting) |
| Expand the clock | See seconds, date, current UTC offset and system time zone. Shima uses Windows time zone settings without location access. |
| Right-click | Bottom view toolbar: switch between music / weather / clock / battery / AGY / clipboard / file shelf / plugins (hidden by default) |
| Drag a file in | Opens the file shelf to stash it; drag out to drop it anywhere |
| Global shortcuts | Unassigned by default. In Settings → Features → Shortcuts, bind expand/collapse, Dot mode, clipboard, file shelf, plugins, settings or hide/show. |

## Privacy

- **Core processing stays local · zero telemetry** — no personal info is collected or uploaded; config, clipboard, and file shelf records stay on your device
- **Content network features off by default · Ed25519-signed opt-out update check** — live lyrics (AMLL TTML DB / NetEase / LRCLIB with per-source toggles), rain forecasts, and weather alerts are all opt-in (right-click the tray icon → Settings → Music & Lyrics / Features → Weather); auto-update only fetches an offline Ed25519-signed static release manifest anonymously on startup (zero telemetry, no device identifiers) and can be turned off in Settings
- **Clipboard history** — clipboard history is kept on this device (`%APPDATA%\Shima\`); persisted text is encrypted with Windows DPAPI for the current user; content that password managers mark as sensitive / excluded from history is skipped; the module can be turned off in Settings
- **Antigravity quota auto-reading** — when a `~/.gemini/antigravity` folder exists, the AGY module turns on automatically and reads its local databases (`conversations/*.db`) and external sync data (`shima-quota-sync` primary, `agy-powertools` fallback) read-only — no writes, no network; turn it off in Settings if you don't want it
- **No credentials** — the AGY module only parses local usage and never displays an account email

## Documentation

- Architecture & performance notes: [docs/DESIGN.md](docs/DESIGN.md)
- Evolution & implementation log: [docs/PLAN.md](docs/PLAN.md)
- Version changelog: [docs/CHANGELOG.md](docs/CHANGELOG.md)
- Contributing guide: [CONTRIBUTING.md](CONTRIBUTING.md)

## Credits

| Project | License | Role |
|---|---|---|
| [IslandX](https://github.com/fttawa/IslandX) | MIT | Upstream core framework, spring engine, G3 corners, base providers |
| [WinIsland](https://github.com/WinIslandProject/WinIsland) | GPL-3.0 | Visual style inspiration & toolbar sizing constants reference (independent implementation, no source included) |


Thanks to the [LINUX DO](https://linux.do) community, where this project is shared in the open-source promotion board. Feedback and suggestions are welcome.

### Contributors

- [@the-snowpear](https://github.com/the-snowpear) — PR #4 (Zero-plugin native AGY context window usage & task checklist progress), PR #5 (Spring task popover animation & external context alert pill)
- [@fttawa](https://github.com/fttawa) — Upstream IslandX creator · PR #6 (Native Windows ARM64 build & cross-architecture update guard)

## License

[MIT](LICENSE) — upstream core © 2026 fttawa; additions and modifications in this version © 2026 Miruku-H
