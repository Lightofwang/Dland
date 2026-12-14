<div align="center">

# Shima 島

**An MIT open-source Dynamic Island for Windows — with Antigravity (AGY) quota monitoring & native AirPods BLE popups**

*画面の上に、静かに浮かぶ小さな島。 — a small island, floating quietly on your screen.*

[Website & Live Demo](https://shima.miruku.tech/en/) · [中文官网](https://shima.miruku.tech/) · [Download Latest](https://github.com/Miruku-H/Shima/releases/latest) · [中文 README](README.md) · [English README](README.en.md)

An open-source evolution of [fttawa/IslandX](https://github.com/fttawa/IslandX) (MIT) · by Miruku

`Windows 10 / 11 (x64 · ARM64)` · `MIT Open Source` · `.NET 10` · `Full-island 120fps+` · `Light / dark adaptive` · `Chinese / English UI` · `100% local-first · zero telemetry`

<br/>

<img src="docs/images/shima/capsule-white-dock.png" width="560" alt="Shima island with the bottom view toolbar" />

</div>

---

Shima brings an **iOS-style fluid Dynamic Island** to the top center of your Windows desktop. At rest it sits as a quiet capsule; when music plays, your AirPods case opens, a file is dragged near, or your Antigravity (`agy`) AI Agent runs, it springs open with staggered physics-based motion. When idle, it detaches from rendering entirely — CPU usage sits at ~0%.

> [!NOTE]
> **Lyrics & weather are off by default**: For privacy, live lyrics (multi-source engine querying AMLL TTML DB / `music.163.com` / LRCLIB with per-source toggles) and weather/rain forecasts never connect automatically. To enable lyrics on first run, **right-click the system tray icon → Settings → Music & Lyrics → enable Show live lyrics** (and **Weather** for forecasts).

## Highlights

- **Antigravity (AGY) quota & context monitor** — dual 5-hour and 7-day quota pools with run-out estimates and custom short account aliases, plus zero-plugin native context window breakdown (8 token categories, ETA & external warning pill) and task checklist progress; parsed strictly read-only on-device, never uploads data or displays emails
- **Multi-source synced lyrics & adaptive headphone latency** — single-master lyrics pipeline preferring community CC0 word-level **AMLL TTML DB**, seamlessly falling back to NetEase `yrc`/`ytlrc` and duration-locked (±3s) **LRCLIB** with MAD translation alignment and live source status; automatic audio latency calibration via Bluetooth VID/PID & transport detection for AirPods and mainstream headphones (adaptive toggle + one-click reset to 0) plus automatic default output switching on newly connected headphones
- **Signature music & lyric animations** — **V7-A Kinetic Typography** title-to-first-lyric magnetic morph (direct matching + cross-language apex 3D flip with 4-point star glint), **Alan Walker AW-2 minimalist ink intro**, **B1 Rose Window** 12-petal interlude with glowing wings, **R1 `×N` echo repeat** with scrolling marquee parity, **Cathedral Prism** instrumental pill (`I N S T R U M E N T A L` / `纯音乐 · 请欣赏`), and **zero-alloc 120fps WASAPI spectrum smoothing**
- **Native AirPods BLE cards** — open-case popup, left/right/case three-part battery across 16 original AirPods / Beats icons, OS Bluetooth anti-crosstalk verification, in-ear auto-pause / 60s auto-resume, and silent startup
- **Full-island 120fps+ fluid form** — G3 continuous-curvature corners (squircle), full-island 120fps+ rendering (no spring tail half-rate throttling, 120fps spectrum & AGY sheen), async sliced cold startup with fluid bloom, rolling-digit clock, seamless marquee; detaches rendering at rest (~0% CPU)
- **Light / dark adaptive** — senses the brightness behind the top of the screen in real time: black island on light backgrounds, white island on dark ones
- **Productivity & system awareness** — DPAPI-encrypted clipboard history (left-click to paste back, right-click to copy, drag out to drop), temporary file shelf (5h default, customizable), separate camera / microphone / location privacy dots, Windows 11 24H2/25H2 one-click Energy Saver (`ForceOff` override below auto threshold), USB and network event toasts, multi-monitor placement & island scaling
- **Secure & reliable** — offline Ed25519-signed auto-updates, native Windows x64 / ARM64 build support, single instance with cross-process wake-up, atomic config persistence, configurable fullscreen game yield

## How Shima Differs from Upstream IslandX

| Area | Upstream `fttawa/IslandX` | `Miruku-H/Shima` |
|---|---|---|
| Core motion & refresh | G3 corners, staggered springs, base providers | Preserved & upgraded to full-island 120fps+ (no tail drop, 120fps zero-alloc spectrum smoothing, async sliced startup, ~0% idle CPU) |
| Music & lyrics | Basic playback controls | AMLL / NetEase YRC / LRCLIB multi-source word-timed lyrics, automatic Bluetooth latency calibration & output switching, plus V7-A / AW-2 / Rose Window / Echo / Cathedral Prism animations |
| Antigravity (AGY) | — | Built-in 5h / 7d dual-pool quota tracker, account aliases, plus zero-plugin native context window, alert pill &amp; task checklist progress (read-only local) |
| AirPods | Basic support | Native BLE 3-part battery, OS Bluetooth anti-crosstalk gate, in-ear auto-pause & 60s auto-resume, silent startup |
| Appearance & Displays | Static theme | Real-time light/dark adaptation, multi-monitor placement, 90% / 100% / 115% scale, warm-cream bilingual Settings UI |
| Productivity, Privacy & Updates | Core cards | DPAPI-encrypted clipboard history, file shelf, opt-in online features, Ed25519-signed auto-updates &amp; Windows ARM64 build support |

## Gallery

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-dark.png" width="420" alt="Music, dark island" /><br/>
      <sub>Music · dark island</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-white.png" width="420" alt="Music, light island" /><br/>
      <sub>Music · light island</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-rose-window.png" width="420" alt="B1 12-petal Rose Window interlude" /><br/>
      <sub>B1 Rose Window interlude · winged starlight</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-instrumental-en.png" width="420" alt="Cathedral Prism instrumental pill" /><br/>
      <sub>Instrumental · Cathedral Prism</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-kinetic-v7a.png" width="420" alt="V7-A Kinetic Typography title to first lyric morph" /><br/>
      <sub>V7-A Kinetic Typography · cross-language flip</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-aw2-sketch.png" width="420" alt="Alan Walker AW-2 minimalist ink intro" /><br/>
      <sub>Alan Walker · AW-2 minimalist ink intro</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/airpods-dark.png" width="420" alt="AirPods open-case card" /><br/>
      <sub>AirPods battery</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/clipboard-white.png" width="420" alt="Clipboard history" /><br/>
      <sub>Clipboard history</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-quota-dark.png" width="420" alt="Antigravity quota" /><br/>
      <sub>AGY dual-pool quota</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-context-dark.png" width="420" alt="AGY context window and task checklist, dark island" /><br/>
      <sub>AGY context window &amp; tasks · dark island</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-context-light.png" width="420" alt="AGY context window and task checklist, light island" /><br/>
      <sub>AGY context window &amp; tasks · light island</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-general-en.png" width="420" alt="Warm-cream Settings center" /><br/>
      <sub>Settings · live Chinese / English switch</sub>
    </td>
  </tr>
</table>

## Getting started

Download the single-file build from [Releases](../../releases) and run it — no .NET runtime installation needed (Windows 10 1809+ / Windows 11 x64; source also supports native ARM64 builds).

To build from source you need the **.NET 10 SDK**:

```powershell
dotnet build IslandX.slnx -c Release

# Self-test
dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release -- --selftest

# Pack a single-file build (x64 default; pass -Arch arm64 for Windows on ARM)
.\tools\pack.ps1
```

## Interactions

| Action | Behavior |
|---|---|
| Hover | The capsule breathes — a subtle scale-up |
| Left-click | Expand / collapse the detail card |
| Expand the clock | See seconds, date, current UTC offset and system time zone. Shima uses Windows time zone settings without location access. |
| Right-click | Bottom view toolbar: switch between music / weather / clock / battery / AGY / clipboard / file shelf |
| Drag a file in | Opens the file shelf to stash it; drag out to drop it anywhere |
| `Ctrl+Alt+I` | Toggle expand / collapse globally (customizable) |
| `Ctrl+Alt+D` | Toggle dot mode (a slim bar at the top) |

## Privacy

- **Core processing stays local · zero telemetry** — no personal info is collected or uploaded; config, clipboard, and file shelf records stay on your device
- **Content network features off by default · Ed25519-signed opt-out update check** — live lyrics (AMLL TTML DB / NetEase / LRCLIB with per-source toggles), rain forecasts, and weather alerts are all opt-in (right-click the tray icon → Settings → Music & Lyrics / Weather); auto-update only fetches an offline Ed25519-signed static release manifest anonymously on startup (zero telemetry, no device identifiers) and can be turned off in Settings
- **Clipboard history** — clipboard history is kept on this device (`%APPDATA%\IslandX\`); persisted text is encrypted with Windows DPAPI for the current user; content that password managers mark as sensitive / excluded from history is skipped; the module can be turned off in Settings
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

### Contributors

- [@the-snowpear](https://github.com/the-snowpear) — PR #4 (Zero-plugin native AGY context window usage & task checklist progress), PR #5 (Spring task popover animation & external context alert pill)
- [@fttawa](https://github.com/fttawa) — Upstream IslandX creator · PR #6 (Native Windows ARM64 build & cross-architecture update guard)

## License

[MIT](LICENSE) — upstream core © 2026 fttawa; additions and modifications in this version © 2026 Miruku-H

---

### ☕ Buy me a coffee

If Shima helped you, a small tip via WeChat is always appreciated — entirely optional, everything stays free either way.

<img src="wechat-reward.jpg" width="220" alt="WeChat tip code" />
