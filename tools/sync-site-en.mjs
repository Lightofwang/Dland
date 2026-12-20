#!/usr/bin/env node
/**
 * Deterministically builds the default English root page (site/index.html) and compatibility
 * English mirror (site/en/index.html) from the Chinese single source of truth (site/zh/index.html).
 * Pre-renders static English HTML, <head> SEO/OG/canonical/hreflang, English JSON-LD,
 * and embeds the captured ZH dictionary so in-page English/Chinese switching works seamlessly.
 */
import fs from "node:fs";
import path from "node:path";
import vm from "node:vm";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, "..");
const zhPath = path.join(repoRoot, "site", "zh", "index.html");
const rootEnPath = path.join(repoRoot, "site", "index.html");
const enDir = path.join(repoRoot, "site", "en");
const enCompatPath = path.join(enDir, "index.html");

const rawSrc = fs.readFileSync(zhPath, "utf8");
const eol = rawSrc.includes("\r\n") ? "\r\n" : "\n";
const src = rawSrc.replace(/\r\n/g, "\n");

// 1. Extract the EN dictionary from site/index.html
const enMatch = src.match(/var EN = (\{[\s\S]*?\n        \});/);
if (!enMatch) throw new Error("Failed to locate `var EN = { ... };` in site/index.html");
const EN = vm.runInNewContext("(" + enMatch[1] + ")");

// 2. Capture all ZH [data-i="key"] innerHTML values and replace with EN[key]
const ZH = {};
// Note: some elements have nested <span> tags inside data-i (e.g. dl1, herofine, b7).
// Parse balanced tags safely for elements carrying data-i="..."
function replaceDataI(html) {
  let out = "";
  let pos = 0;
  const openRe = /<([a-zA-Z0-9-]+)([^>]*\bdata-i="([^"]+)"[^>]*)>/g;

  while (true) {
    openRe.lastIndex = pos;
    const m = openRe.exec(html);
    if (!m) {
      out += html.slice(pos);
      break;
    }
    const [fullOpen, tagName, attrs, key] = m;
    const tagStart = m.index;
    const contentStart = tagStart + fullOpen.length;

    // Find matching closing tag accounting for nested tags of the same tagName
    let depth = 1;
    let cursor = contentStart;
    const tokenRe = new RegExp(`<(\\/?)${tagName}\\b[^>]*>`, "gi");
    tokenRe.lastIndex = cursor;
    let closeStart = -1;
    let closeEnd = -1;
    while (depth > 0) {
      const tm = tokenRe.exec(html);
      if (!tm) throw new Error(`Unclosed <${tagName} data-i="${key}">`);
      if (tm[1] === "/") {
        depth--;
        if (depth === 0) {
          closeStart = tm.index;
          closeEnd = tm.index + tm[0].length;
        }
      } else if (!tm[0].endsWith("/>")) {
        depth++;
      }
    }

    const innerZh = html.slice(contentStart, closeStart);
    if (!(key in ZH)) ZH[key] = innerZh;
    const innerEn = EN[key] != null ? EN[key] : innerZh;

    out += html.slice(pos, contentStart) + innerEn + html.slice(closeStart, closeEnd);
    pos = closeEnd;
  }
  return out;
}

// Capture #statement-text ZH text
const stRe = /(<p class="x-statement" id="statement-text" data-i-words="statement">)([\s\S]*?)(<\/p>)/;
const stMatch = src.match(stRe);
if (!stMatch) throw new Error("Failed to locate #statement-text");
ZH.statement = stMatch[2];

let enHtml = replaceDataI(src);
enHtml = enHtml.replace(stRe, `$1${EN.statement}$3`);

// 3. Switch html lang, page-lang, and language toggle state
function mustReplace(str, target, replacement, label) {
  if (!str.includes(target)) throw new Error(`Missing expected target for ${label}`);
  return str.replace(target, replacement);
}

enHtml = mustReplace(
  enHtml,
  '<html lang="zh-CN" data-page-lang="zh">',
  '<html lang="en" data-page-lang="en">',
  "html lang"
);

enHtml = mustReplace(
  enHtml,
  '<title>Shima 島 — 开源 Windows 灵动岛 · Antigravity (AGY) 额度与 AirPods 弹窗</title>',
  '<title>Shima 島 — Open-Source Dynamic Island for Windows · Antigravity (AGY) Quota &amp; AirPods</title>',
  "title"
);

enHtml = mustReplace(
  enHtml,
  '<meta name="description" content="Shima 島 是一款 MIT 开源的 iOS 风格 Windows 10/11 灵动岛（iOS-style Dynamic Island for Windows）：主打 Antigravity（agy）AI Agent 双池额度监控与 AirPods 原生 BLE 电量弹窗和入耳检测，另有音乐逐句歌词、剪贴板中转与系统隐私感知。核心功能本地运行、零遥测，空闲 CPU 约 0%。" />',
  '<meta name="description" content="Shima 島 is a free, MIT open-source, iOS-style fluid Dynamic Island for Windows 10/11: featuring local Antigravity (agy) AI Agent dual-pool quota monitoring, native AirPods BLE battery popups with in-ear auto-pause/resume, live lyrics, clipboard history, and file shelf. 100% local, zero telemetry, ~0% idle CPU." />',
  "meta description"
);

enHtml = mustReplace(
  enHtml,
  '<meta name="keywords" content="Windows 灵动岛, 开源灵动岛, iOS 风格灵动岛, iOS-style Dynamic Island for Windows, Antigravity 额度监控, agy, agent-agy, AI Agent quota, AirPods Windows 弹窗, Shima" />',
  '<meta name="keywords" content="iOS-style Dynamic Island for Windows, open source Dynamic Island Windows 11, Antigravity quota monitor, agy, agent-agy, AI Agent quota Windows, AirPods battery popup Windows, Shima" />',
  "meta keywords"
);

enHtml = mustReplace(
  enHtml,
  '<link rel="canonical" href="https://shima.miruku.tech/zh/" />',
  '<link rel="canonical" href="https://shima.miruku.tech/" />',
  "canonical"
);

enHtml = mustReplace(
  enHtml,
  '<meta property="og:locale" content="zh_CN" />\n    <meta property="og:locale:alternate" content="en_US" />',
  '<meta property="og:locale" content="en_US" />\n    <meta property="og:locale:alternate" content="zh_CN" />',
  "og:locale"
);

enHtml = mustReplace(
  enHtml,
  '<meta property="og:title" content="Shima 島 — 开源 Windows 灵动岛 · Antigravity (AGY) 额度与 AirPods 弹窗" />',
  '<meta property="og:title" content="Shima 島 — Open-Source Dynamic Island for Windows · Antigravity (AGY) Quota &amp; AirPods" />',
  "og:title"
);

enHtml = mustReplace(
  enHtml,
  '<meta property="og:description" content="MIT 开源的 iOS 风格 Windows 10/11 灵动岛：支持 Antigravity (agy) AI Agent 双池额度监控、AirPods 原生 BLE 电量与入耳检测、逐句歌词、剪贴板与文件中转。核心功能本地运行、零遥测，空闲 CPU 约 0%。" />',
  '<meta property="og:description" content="MIT open-source, iOS-style Dynamic Island for Windows 10/11 with Antigravity (agy) AI Agent dual-pool quota tracking, native AirPods BLE battery popups &amp; in-ear detection, live lyrics, and clipboard/file shelf. 100% local, zero telemetry, ~0% idle CPU." />',
  "og:description"
);

enHtml = mustReplace(
  enHtml,
  '<meta property="og:url" content="https://shima.miruku.tech/zh/" />',
  '<meta property="og:url" content="https://shima.miruku.tech/" />',
  "og:url"
);

enHtml = mustReplace(
  enHtml,
  '<meta property="og:image:alt" content="Shima 島 — 开源 Windows 灵动岛界面：AirPods 原生电量弹窗与 Antigravity 双池额度卡片" />',
  '<meta property="og:image:alt" content="Shima 島 open-source Dynamic Island for Windows showing native AirPods battery card and Antigravity dual-pool quota monitor" />',
  "og:image:alt"
);

enHtml = mustReplace(
  enHtml,
  '<meta name="twitter:title" content="Shima 島 — 开源 Windows 灵动岛 · Antigravity (AGY) 额度与 AirPods 弹窗" />',
  '<meta name="twitter:title" content="Shima 島 — Open-Source Dynamic Island for Windows · Antigravity (AGY) Quota &amp; AirPods" />',
  "twitter:title"
);

enHtml = mustReplace(
  enHtml,
  '<meta name="twitter:description" content="MIT 开源的 iOS 风格 Windows 10/11 灵动岛：Antigravity (agy) AI Agent 额度监控、AirPods 原生 BLE 电量与入耳检测、逐句歌词、剪贴板中转。核心功能本地运行，空闲 CPU 约 0%。" />',
  '<meta name="twitter:description" content="MIT open-source, iOS-style Dynamic Island for Windows 10/11: Antigravity (agy) AI Agent quota tracking, native AirPods BLE battery &amp; in-ear detection, live lyrics, clipboard &amp; file shelf. 100% local, ~0% idle CPU." />',
  "twitter:description"
);

// 4. Replace JSON-LD block with English version
const enJsonLd = {
  "@context": "https://schema.org",
  "@graph": [
    {
      "@type": "SoftwareApplication",
      name: "Shima 島",
      alternateName: ["Shima", "Shima Dynamic Island"],
      description:
        "Free, MIT open-source, iOS-style fluid Dynamic Island for Windows 10 and Windows 11. Features local Antigravity (agy) AI Agent dual-pool quota monitoring, native AirPods BLE open-case battery popups with in-ear auto-pause/resume and anti-crosstalk, live lyrics, WASAPI spectrum, clipboard history, temporary file shelf, and real-time light/dark adaptation. 100% local, zero telemetry, ~0% idle CPU.",
      applicationCategory: "UtilitiesApplication",
      operatingSystem: "Windows 10 (1809+), Windows 11 (x64)",
      softwareVersion: JSON.parse(fs.readFileSync(path.join(repoRoot, "site", "update.json"), "utf8")).version,
      license: "https://opensource.org/licenses/MIT",
      isAccessibleForFree: true,
      inLanguage: ["en", "zh-CN"],
      url: "https://shima.miruku.tech/",
      downloadUrl: "https://shima.miruku.tech/download/latest/Shima.exe",
      codeRepository: "https://github.com/Miruku-H/Shima",
      image: "https://shima.miruku.tech/og-card.png",
      author: {
        "@type": "Person",
        name: "Miruku-H",
        url: "https://github.com/Miruku-H",
      },
      offers: {
        "@type": "Offer",
        price: "0",
        priceCurrency: "USD",
      },
      featureList: [
        "Antigravity (AGY) 5-hour and 7-day dual-pool quota, zero-plugin context window breakdown & task checklist progress (read-only local, never shows emails)",
        "Native AirPods BLE open-case battery popup, anti-crosstalk verification, 60s in-ear auto-resume & automatic Bluetooth headphone latency calibration / output switching",
        "AMLL / NetEase YRC / LRCLIB multi-source word-timed lyrics, 120fps zero-alloc spectrum & playback controls",
        "DPAPI-encrypted local clipboard history and customizable temporary file shelf",
        "Separate camera, mic, and location privacy dots, Win11 Energy Saver override & real-time light/dark background adaptation",
        "G3 continuous-curvature corners, full-island 120fps+ morphing, Ed25519-signed updates & ~0% CPU at rest",
      ],
    },
    {
      "@type": "FAQPage",
      mainEntity: [
        {
          "@type": "Question",
          name: "Is Shima free and open source?",
          acceptedAnswer: {
            "@type": "Answer",
            text: "Yes. Shima is free and open source under the MIT license on GitHub (Miruku-H/Shima). Releases ship as a single self-contained .exe with no .NET install required and zero ads or paywalls.",
          },
        },
        {
          "@type": "Question",
          name: "How does Shima differ from upstream fttawa/IslandX?",
          acceptedAnswer: {
            "@type": "Answer",
            text: "Built on IslandX's G3 corners and staggered spring engine, Shima adds local Antigravity (AGY) dual-pool quota monitoring, native AirPods BLE battery cards with in-ear auto-pause/resume and anti-crosstalk, real-time light/dark adaptation, clipboard history & file shelf, multi-monitor scaling, and a bilingual Settings center.",
          },
        },
        {
          "@type": "Question",
          name: "Which Windows versions and AirPods models are supported?",
          acceptedAnswer: {
            "@type": "Answer",
            text: "Supports Windows 10 (1809+) and Windows 11 (x64). The AirPods module supports AirPods 1–4, AirPods Pro, AirPods Max, and Beats models, verifies your OS Bluetooth connection to block nearby strangers' earbuds, and pauses/resumes automatically when removed or put back within 60 seconds.",
          },
        },
        {
          "@type": "Question",
          name: "Does Shima upload private data or read credentials?",
          acceptedAnswer: {
            "@type": "Answer",
            text: "No. Core features run 100% locally with zero telemetry. Persisted clipboard history is encrypted with Windows DPAPI, lyrics and weather stay off until opted in, and the Antigravity (AGY) module parses local usage read-only without reading credentials or displaying email addresses.",
          },
        },
      ],
    },
  ],
};

const jsonLdBlockRe = /<!-- __JSONLD_START__ -->[\s\S]*?<!-- __JSONLD_END__ -->/;
if (!jsonLdBlockRe.test(enHtml)) throw new Error("Missing JSON-LD markers");
enHtml = enHtml.replace(
  jsonLdBlockRe,
  `<!-- __JSONLD_START__ -->\n    <script type="application/ld+json">\n${JSON.stringify(enJsonLd, null, 2)
    .split("\n")
    .map((l) => "      " + l)
    .join("\n")}\n    </script>\n    <!-- __JSONLD_END__ -->`
);

// 5. Language switch button initial pressed state
enHtml = mustReplace(
  enHtml,
  `<div class="x-lang" id="lang-switch" data-l="zh" role="group" aria-label="Language">\n            <span class="x-lang__thumb" aria-hidden="true"></span>\n            <button type="button" id="lang-en" aria-pressed="false">EN</button>\n            <button type="button" id="lang-zh" aria-pressed="true">中文</button>\n          </div>`,
  `<div class="x-lang" id="lang-switch" data-l="en" role="group" aria-label="Language">\n            <span class="x-lang__thumb" aria-hidden="true"></span>\n            <button type="button" id="lang-en" aria-pressed="true">EN</button>\n            <button type="button" id="lang-zh" aria-pressed="false">中文</button>\n          </div>`,
  "lang-switch toggle"
);

// 6. Localize static image alt texts and sim-agy button
const altPairs = [
  [
    'alt="海岛上的双塔教堂，白昼映在清澈浅滩，夜晚银河横过海面"',
    'alt="A twin-spired island cathedral above sunlit shallows by day and beneath the Milky Way at night"',
  ],
  ['alt="深色音乐岛的播放、音量与输出切换"', 'alt="Dark music island with playback, volume and output controls"'],
  ['alt="浅色音乐岛的播放、音量与输出切换"', 'alt="Light music island with playback, volume and output controls"'],
  ['alt="收起态实时双语歌词与光学居中"', 'alt="Optically centered compact pill with live bilingual lyrics"'],
  ['alt="浅色岛双语歌词与六段频谱"', 'alt="Light island with bilingual lyrics and a six-band spectrum"'],
  ['alt="间奏等待时的十二瓣玫瑰彩窗"', 'alt="Twelve-petal stained-glass rose window during song interludes"'],
  ['alt="间奏彩窗退场光虹展幕过渡"', 'alt="Prismatic unfurl transition from stained-glass interlude back to lyrics"'],
  ['alt="后台听歌右侧 32×32 律动小球"', 'alt="Detached 32x32 background music spectrum orb beside adaptive white clock"'],
  ['alt="AirPods 开盖弹窗，左右耳与充电盒电量"', 'alt="AirPods open-case popup showing left, right and case battery"'],
  ['alt="Antigravity 双池额度卡片"', 'alt="Antigravity dual-pool quota card"'],
  ['alt="Antigravity 上下文窗口与任务清单进度（深色岛）"', 'alt="Antigravity context window usage &amp; task checklist progress (dark island)"'],
  ['alt="Antigravity 上下文窗口与任务清单进度（浅色岛）"', 'alt="Antigravity context window usage &amp; task checklist progress (light island)"'],
  ['src="/settings-general-zh.png?v=150"', 'src="/settings-general-en.png?v=150"'],
  ['alt="剪贴板历史卡片"', 'alt="Clipboard history card"'],
  ['alt="文件中转站"', 'alt="Temporary file shelf"'],
  ['alt="分体隐私指示点"', 'alt="Separate camera, microphone and location privacy dots"'],
  ['alt="展开时钟，秒数与本地 UTC 系统时区"', 'alt="Expanded clock showing live seconds and Windows UTC time zone"'],
  ['alt="一键省电"', 'alt="One-tap battery power saver"'],
  ['alt="天气与降水图表"', 'alt="Weather and rain forecast chart"'],
  ['alt="深色背景上的白色胶囊"', 'alt="White capsule adapting to a dark desktop background"'],
  ['alt="G3 圆角曲率构成示意"', 'alt="G3 continuous-curvature corner geometry diagram"'],
  ['alt="胶囊展开为卡片的逐帧形变"', 'alt="Frame-by-frame morphing from capsule to expanded card"'],
  ['alt="Shima 设置中心，常规页"', 'alt="Shima Settings center general tab"'],
  ['aria-label="五款动态玫瑰彩窗互动演示"', 'aria-label="Interactive showcase of five dynamic rose stained-glass windows"'],
  ['id="sim-agy">运行 agy</button>', 'id="sim-agy">Simulate an AGY run</button>'],
];
for (const [a, b] of altPairs) {
  enHtml = mustReplace(enHtml, a, b, `alt/label ${a.slice(0, 30)}`);
}

// 7. Embed pre-captured ZH dictionary so clicking 中文 on /en/ restores Chinese verbatim
const zhInitRe = /\/\* __ZH_INIT_START__ \*\/[\s\S]*?\/\* __ZH_INIT_END__ \*\//;
if (!zhInitRe.test(enHtml)) throw new Error("Missing __ZH_INIT__ markers");
const safeZhJson = JSON.stringify(ZH).replace(/<\/script>/gi, "<\\/script>");
enHtml = enHtml.replace(
  zhInitRe,
  `/* __ZH_INIT_START__ */\n        var ZH = ${safeZhJson};\n        var stEl = $("#statement-text");\n        /* __ZH_INIT_END__ */`
);

fs.mkdirSync(enDir, { recursive: true });
const outHtml = eol === "\r\n" ? enHtml.replace(/\n/g, "\r\n") : enHtml;
const outNorm = outHtml.replace(/\r\n/g, "\n");
if (process.argv.includes("--check")) {
  for (const target of [rootEnPath, enCompatPath]) {
    if (!fs.existsSync(target) || fs.readFileSync(target, "utf8").replace(/\r\n/g, "\n") !== outNorm) {
      throw new Error(`English page is out of date: ${target}`);
    }
  }
} else {
  fs.writeFileSync(rootEnPath, outHtml, "utf8");
  fs.writeFileSync(enCompatPath, outHtml, "utf8");
}
console.log(
  `Generated ${rootEnPath} & ${enCompatPath} (${Buffer.byteLength(outHtml, "utf8")} bytes, ${Object.keys(ZH).length} i18n keys synced).`
);
