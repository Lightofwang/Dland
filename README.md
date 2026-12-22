<div align="center">

<img src="site/apple-touch-icon.png" width="76" height="76" alt="Shima 落日海湾图标" />

# Shima 島

**MIT 开源的 Windows 桌面灵动岛 · 主打 Antigravity (AGY) 监控、AirPods 原生电量与多源精准歌词**

*画面の上に、静かに浮かぶ小さな島。*

<p>
  <a href="https://github.com/Miruku-H/Shima/releases/latest"><img src="https://img.shields.io/github/v/release/Miruku-H/Shima?style=flat-square&color=141413&labelColor=EFECE2&label=Shima" alt="Latest Release" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-141413?style=flat-square&labelColor=EFECE2" alt="MIT License" /></a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011%20(x64%20%C2%B7%20ARM64)-141413?style=flat-square&labelColor=EFECE2" alt="Windows 10/11 x64 ARM64" />
  <img src="https://img.shields.io/badge/.NET-10-141413?style=flat-square&labelColor=EFECE2" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Refresh-120fps%2B%20%C2%B7%20~0%25%20Idle-141413?style=flat-square&labelColor=EFECE2" alt="120fps+ ~0% Idle" />
  <img src="https://img.shields.io/badge/Privacy-100%25%20Local%20%C2%B7%20Zero%20Telemetry-141413?style=flat-square&labelColor=EFECE2" alt="Zero Telemetry" />
</p>

[官网与在线交互演示](https://shima.miruku.tech/) · [中文官网](https://shima.miruku.tech/zh/) · [下载最新版](https://github.com/Miruku-H/Shima/releases/latest) · [中文 README](README.md) · [English README](README.en.md)

⭐ 如果 Shima 对你有用，欢迎点个 Star，这是对独立开发者最直接的支持，也能帮更多人发现它。

基于 [fttawa/IslandX](https://github.com/fttawa/IslandX)（MIT）深度演进的开源版本 · by Miruku

<br/>

<img src="docs/images/shima/readme-hero.png" width="900" alt="Shima 浅色与深色桌面自适应总览：实时双语歌词、展开音乐播放器、后台律动小球与底部视图工具栏" />

</div>

---

Shima 常驻屏幕顶部中央，还原 iOS 原生灵动岛流体质感（iOS-style fluid Dynamic Island），平时是一颗安静的胶囊；音乐响起、AirPods 开盖、文件拖近或运行 Antigravity（`agy`）AI Agent 时，它会以错峰物理弹簧自然展开。空闲时自动摘除渲染，CPU 占用约 0%。

> [!NOTE]
> - **歌词与天气默认关闭**：出于隐私考量，逐句歌词（多源引擎按需查询 AMLL TTML DB / `music.163.com` / LRCLIB，支持独立源开关）与天气/降水预报默认不会自动联网。首次使用如需开启，请**右键右下角系统托盘图标 → 设置 → 音乐与歌词 → 开启「显示逐句歌词」**（天气可在「功能 → 天气」中开启）。
> - **音频延迟可自由微调到最舒服的 Timing**：不同播放器、蓝牙耳机与个人听感节奏各有差异——随时可在**设置 → 音乐与歌词**中开启/关闭自动校准，并独立拖动「扬声器 / 耳机」偏移滑块，把歌词同步调成自己听起来最舒服的 timing（歌词偏早向右拉，偏慢向左拉）。

## v1.5.1 近期新功能与升级

- **安装版 + 免安装版双形态与 Brotli 压缩更新** — 新增双语当前用户安装包 `Shima-Setup.exe`（免管理员权限、自动集成开始菜单与系统卸载，卸载默认保留配置），同时完整保留免安装单文件 `Shima.exe`；应用内自动更新升级优先下载 `Shima.exe.br` 压缩包（约 70 MB），校验还原原程序 SHA-256 并在异常时自动回落原始 `.exe`
- **插件预览（开发版）** — 在「设置 → 插件」启用 Codex 额度只读样例，再到「功能 → 右键工具栏布局」打开默认隐藏的「插件」入口，即可右键点击岛体查看。可在「管理」中切换四种虚构数据，也可将一个数字固定在右侧。样例默认关闭，不联网、不读取账户、不执行外部程序。
- **悬停自动展开、托盘一键暂隐与网易云引导** — 设置页「通用」新增「悬停自动展开」开关（鼠标移入即刻展开、移开即刻回弹）；系统托盘右键菜单新增「隐藏灵动岛」开关（不退出驻留、0% 空闲 CPU 暂隐，抗全屏与热键反跳）；设置页「音乐与歌词」提供按需打开的网易云音乐开启 SMTC 三步动画引导
- **歌词同步与间奏彩窗增强** — 新增单曲独立歌词偏移记忆与防卡顿 WASAPI 延迟自校准，系统性修复播放倍速、休眠恢复、切歌进度与多源译文对齐；六款间奏彩窗（含最初的「教堂彩窗」）已点亮刻度随音乐向内律动。[在线预览六款彩窗](https://shima.miruku.tech/zh/#rose-showcase)
- **全栈低耗与暖米白设置中心** — 锁屏/息屏/全屏自动暂停渲染保持 120fps+ 与 ~0% 空闲 CPU，搭配落日海湾图标、昼夜教堂交互预览、免登录私密反馈与 Ed25519 离线签名双链更新

## 核心亮点

- **Antigravity (AGY) 额度与上下文监控** — 同步展示 5 小时与 7 天双池额度及见底预估，支持多账号自定义短别名；内置零插件原生上下文窗口拆解（8 类 Token 占比、触顶 ETA 与外置预警微胶囊）及任务清单进度，纯本地只读解析、不联网、不读凭据、绝不展示邮箱
- **多源精准歌词、音乐控制与后台小球** — 单一主时间轴歌词引擎优先匹配 **AMLL TTML DB**，无缝回落网易云逐字 `yrc`/`ytlrc` 与 **LRCLIB**（支持 MAD 锚点译文对齐与实时源状态展示）；内置音量滑条与输出设备快切、主流耳机自动延迟校准与新连非免提耳机自动切输出，搭配 **120fps 零分配指数平滑频谱**、后台听歌 32×32 律动小球与**经典灵动点**（播放音乐时仍保持 68×8 细条，悬停即展开）
- **AirPods 原生 BLE 卡片** — 开盖弹窗、左右耳与充电盒三栏电量（16 款原创 AirPods / Beats 矢量图标）、系统蓝牙防串台校验、摘下自动暂停与 60 秒内戴回自动续播，开机静默不打扰
- **全岛 120fps+ 流体形态** — G3 连续曲率圆角、错峰物理弹簧、全岛 120fps+ 原生高刷、收起态内容光学居中、单数字滚动时钟、展开态秒数与本地 UTC 时区卡片、无缝跑马灯；空闲自动停渲，CPU 约 0%
- **深 / 浅背景实时自适应** — 实时感知屏幕顶部明暗，浅底黑岛、深底白岛，跨窗切换柔和自然，不与标题栏融为一体
- **效率与系统感知** — 剪贴板历史（DPAPI 本地加密，左键回填 / 右键复制 / 拖出投放）、临时文件中转站（默认 5 小时可自定义）、摄像头 / 麦克风 / 定位三色分体隐私指示点、Win11 24H2/25H2 一键省电（支持低电量自动省电强关覆写）、降水预报柱状图、U 盘与网络轻提示、多显示器定位与 90% / 100% / 115% 缩放
- **安全与可靠** — Ed25519 离线签名自动更新与国内/海外双链选路、设置页内置免登录私密意见反馈、Windows x64 / ARM64 原生支持、单实例跨进程唤醒、配置原子持久化与全屏游戏自动让位

## 界面画廊

界面截图由 Shima 的 Windows 客户端以 2 倍分辨率渲染。曲目、歌词、设备状态和额度均为示例数据。

### 音乐、实时歌词与后台律动

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-dark.png" width="420" alt="音乐播放器（深色岛）" /><br/>
      <sub>展开音乐卡片 · 深色岛（音量滑条与输出切换）</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-white.png" width="420" alt="音乐播放器（浅色岛）" /><br/>
      <sub>展开音乐卡片 · 自适应浅色岛</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-lyrics-dark.png" width="420" alt="收起态实时双语歌词" /><br/>
      <sub>深色岛 · 双语歌词在封面与六段频谱之间居中</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-lyrics-light.png" width="420" alt="浅色岛双语歌词与六段频谱" /><br/>
      <sub>浅色岛 · 同一句歌词与频谱</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/shima/music-orb-light.png" width="420" alt="后台听歌 32×32 律动小球" /><br/>
      <sub>后台听歌右侧 32×32 律动小球 · 单击回音乐</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-interlude-rose.png" width="360" alt="间奏等待时的十二瓣玫瑰彩窗" /><br/>
      <sub>间奏彩窗 · 六款设计随播放进度点亮</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-interlude-exit.png" width="420" alt="间奏彩窗退场光虹展幕过渡" /><br/>
      <sub>彩窗退场光虹展幕 · 同色光棱丝滑唤醒歌词（另有隐藏彩蛋待发现）</sub>
    </td>
  </tr>
</table>

### Antigravity (AGY) 额度与上下文监控

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-quota-dark.png" width="420" alt="Antigravity 双池额度卡片" /><br/>
      <sub>5h / 7d 双池额度 · 见底预估与多账号切换</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-context-dark.png" width="420" alt="AGY 上下文窗口与任务进度（深色岛）" /><br/>
      <sub>零插件原生上下文拆解与任务进度 · 深色岛</sub>
    </td>
  </tr>
  <tr>
    <td align="center" colspan="2">
      <img src="docs/images/shima/agy-context-light.png" width="600" alt="AGY 上下文窗口与任务进度（浅色岛）" /><br/>
      <sub>AGY 上下文窗口与任务进度 · 自适应浅色岛</sub>
    </td>
  </tr>
</table>

### AirPods、展开时钟、效率与系统感知

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/airpods-dark.png" width="420" alt="AirPods 开盖三栏电量卡片" /><br/>
      <sub>AirPods 原生 BLE 开盖电量 · 16 款原创图标</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/clock-expanded-dark.png" width="420" alt="展开时钟与本地时区卡片" /><br/>
      <sub>展开时钟 · 秒数、本地日期与 UTC 系统时区</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/clipboard-white.png" width="420" alt="DPAPI 加密剪贴板历史" /><br/>
      <sub>剪贴板历史 · 左键回填 / 右键复制 / 拖出投放</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/files-shelf.png" width="420" alt="临时文件中转站" /><br/>
      <sub>临时文件中转站 · 拖入暂存与自定义留存时长</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/battery-powersaver.png" width="420" alt="电量与 Win11 一键省电" /><br/>
      <sub>电池与 Win11 24H2/25H2 一键省电覆写</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/weather-chart.png" width="420" alt="天气与逐段降水柱状图" /><br/>
      <sub>天气实况与短临降水柱状图</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/privacy-dots.png" width="420" alt="三色分体隐私指示点" /><br/>
      <sub>摄像头 / 麦克风 / 定位三色分体隐私指示点</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/capsule-white-dock.png" width="420" alt="浅色胶囊与底部视图工具栏" /><br/>
      <sub>光学居中胶囊与右键底部视图工具栏</sub>
    </td>
  </tr>
</table>

### 暖米白宣纸风设置中心与托盘菜单

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-general-zh.png" width="420" alt="暖米白设置中心 · 通用与外观" /><br/>
      <sub>通用与外观 · 昼夜教堂交互预览与最小化顶栏</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-music-zh.png" width="420" alt="暖米白设置中心 · 音乐与歌词" /><br/>
      <sub>音乐与歌词 · AMLL / LRCLIB 多源开关与延迟微调引导</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-about-zh.png" width="420" alt="暖米白设置中心 · 关于与私密反馈" /><br/>
      <sub>关于 Shima · Ed25519 签名更新与免登录私密意见反馈</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/tray-menu-zh.png" width="230" alt="暖米白宣纸风托盘右键菜单" /><br/>
      <sub>暖米白托盘菜单 · 版本号与 EN / 中文即时切换</sub>
    </td>
  </tr>
</table>

### 细节工艺：G3 连续曲率圆角与错峰弹簧

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/g3-corner-4x.png" width="420" alt="G3 连续曲率圆角与普通圆角对比示意" /><br/>
      <sub>G3 七次多项式连续曲率圆角 · 同心嵌套无接缝</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/morph-expand.png" width="320" alt="胶囊展开为音乐卡片的 WPF 弹簧动画逐帧截图" /><br/>
      <sub>错峰物理弹簧形变 · 宽先冲出、高随后跟上</sub>
    </td>
  </tr>
</table>

## 与上游 IslandX 的主要差异

| 维度 | 上游 `fttawa/IslandX` | 本项目 `Miruku-H/Shima` |
|---|---|---|
| 核心动效与高刷 | G3 圆角、错峰弹簧、基础 Provider | 完整继承，并升级全岛 120fps+ 原生高刷、电源感知休眠、排版与路径缓存及 120fps 频谱平滑（空闲停渲 ~0% CPU） |
| 音乐与歌词 | 基础播放控制 | AMLL / 网易云 YRC / LRCLIB 多源逐字对时、WASAPI 自校准与耳机延迟适配、音量滑条、自动切输出与后台 32×32 律动小球 |
| Antigravity (AGY) | — | 内置 5h / 7d 双池额度监控、多账号别名，以及零插件原生上下文窗口、预警微胶囊与任务清单进度（本地只读） |
| AirPods | 基础支持 | 原生 BLE 三栏电量、16 款原创图标、OS 蓝牙连接防串台、入耳检测 60 秒自动续播与开机静默 |
| 外观与多屏 | 固定主题 | 实时深浅背景黑白自适应、光学居中、展开秒数与 UTC 时区时钟、多显示器定位、90% / 100% / 115% 缩放与暖米白双语设置中心/托盘 |
| 效率、隐私与更新 | 基础卡片 | DPAPI 加密剪贴板、文件中转站、免登录私密意见反馈、联网功能默认关闭、Ed25519 离线签名双链更新与 Windows ARM64 构建支持 |

## 快速开始

前往 [Releases](../../releases) 或 [官方网站](https://shima.miruku.tech/zh/) 下载 **Windows 安装版（`Shima-Setup.exe`）** 或 **免安装单文件版（`Shima.exe`）**——两种版本共用本地设置，无需安装 .NET 运行时（Windows 10 1809+ / Windows 11 x64；源码同步支持 ARM64 原生编译）。

从源码编译需要 **.NET 10 SDK**：

```powershell
dotnet build Shima.slnx -c Release

# 自检
dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release -- --selftest
dotnet run --project tools/PluginProbe/PluginProbe.csproj -c Release

# 打包单文件（默认 x64；ARM64 可加 -Arch arm64）
.\tools\pack.ps1

# 基于 dist\Shima.exe 生成安装包 Shima-Setup.exe、压缩更新包 Shima.exe.br 与校验清单
$iscc = .\tools\get-inno.ps1 -Directory $env:TEMP\shima-inno
.\tools\pack-distribution.ps1 -Iscc $iscc
```

## 交互

| 操作 | 行为 |
|---|---|
| 悬停 | 胶囊轻微呼吸放大（可在设置开启「悬停自动展开」：移入即刻展开、移开即刻回弹） |
| 左键点击 | 展开 / 收起详情卡片 |
| 右键托盘 | 切换灵动点、外观/语言或一键开启「隐藏灵动岛」（0% CPU 暂隐而不退出） |
| 展开时钟 | 左侧显示本地秒数与日期，右侧显示 UTC 偏移与系统时区；读取 Windows 时区设置，无需定位 |
| 右键点击 | 底部视图工具栏，临时切换音乐 / 天气 / 时钟 / 电池 / AGY / 剪贴板 / 中转站 / 插件（默认隐藏） |
| 拖入文件 | 展开文件中转站暂存，随时拖出投放 |
| 全局快捷键 | 默认不绑定。在「设置 → 功能 → 快捷键」可分别设置展开与收起、灵动点、剪贴板、文件中转、插件、设置和暂隐与显示。 |

## 隐私

- **核心本地处理 · 零遥测** — 核心数据均在本机处理，不收集、不上传任何个人信息；配置、剪贴板与中转站记录只留在本地
- **内容联网默认关闭 · Ed25519 签名匿名更新可关** — 逐句歌词（AMLL TTML DB / 网易云 / LRCLIB，支持单源开关）、降水预报与气象预警均默认关闭，需由用户显式开启（右键托盘图标 → 设置 → 音乐与歌词 / 功能 → 天气）；自动更新仅在启动时匿名查询经 Ed25519 离线签名的静态版本清单（零遥测、不上传任何设备标识），可在设置中随时关闭
- **剪贴板历史** — 剪贴板历史默认记录在本机（`%APPDATA%\Shima\`），落盘文本经 Windows DPAPI 按当前用户加密；密码管理器标记为敏感 / 不入历史的内容会被跳过；可在设置中关闭该模块
- **Antigravity 额度自动读取** — 检测到 `~/.gemini/antigravity` 目录时自动启用 AGY 模块，以只读方式读取其本地数据库（`conversations/*.db`）与外部同步数据（优先 `shima-quota-sync`，兼容 `agy-powertools`），不写入、不联网；不需要时可在设置中关闭
- **不读凭据** — AGY 模块只解析本地用量，绝不展示账号邮箱

## 文档

- 架构设计与性能实测：[docs/DESIGN.md](docs/DESIGN.md)
- 演进与实施记录：[docs/PLAN.md](docs/PLAN.md)
- 版本更新日志：[docs/CHANGELOG.md](docs/CHANGELOG.md)
- 参与贡献指南：[CONTRIBUTING.md](CONTRIBUTING.md)

## 致谢

| 项目 | 许可 | 说明 |
|---|---|---|
| [IslandX](https://github.com/fttawa/IslandX) | MIT | 上游核心框架、弹簧引擎、G3 圆角与基础 Provider |
| [WinIsland](https://github.com/WinIslandProject/WinIsland) | GPL-3.0 | 视觉风格启发与工具栏外观尺寸常量参照（独立实现，非源码引入） |


感谢 [LINUX DO](https://linux.do) 社区，本项目已在社区开源推广板块分享，欢迎佬友反馈与建议。

### 贡献者

- [@the-snowpear](https://github.com/the-snowpear) — PR #4（AGY 零插件原生上下文窗口占用与任务清单进度）、PR #5（任务浮层弹性浮出动画与上下文预警外置微胶囊）
- [@fttawa](https://github.com/fttawa) — 上游 IslandX 原作者 · PR #6（Windows ARM64 原生构建与跨架构更新防护）

## 许可

[MIT](LICENSE) — 上游核心代码 © 2026 fttawa；本版本新增与修改部分 © 2026 Miruku-H
