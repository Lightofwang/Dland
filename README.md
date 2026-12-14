<div align="center">

# Shima 島

**MIT 开源的 Windows 桌面灵动岛 · 主打 Antigravity (AGY) 额度监控与 AirPods 原生电量弹窗**

*画面の上に、静かに浮かぶ小さな島。*

[官网与交互演示](https://shima.miruku.tech/) · [English Site](https://shima.miruku.tech/en/) · [下载最新版](https://github.com/Miruku-H/Shima/releases/latest) · [中文 README](README.md) · [English README](README.en.md)

基于 [fttawa/IslandX](https://github.com/fttawa/IslandX)（MIT）深度演进的开源版本 · by Miruku

`Windows 10 / 11 (x64 · ARM64)` · `MIT 开源` · `.NET 10` · `全岛 120fps+ 高刷` · `黑 / 白自适应` · `中 / 英双语` · `100% 本地优先 · 零遥测`

<br/>

<img src="docs/images/shima/capsule-white-dock.png" width="560" alt="Shima 灵动岛与底部视图工具栏" />

</div>

---

Shima 常驻屏幕顶部中央，还原 iOS 原生灵动岛流体质感（iOS-style fluid Dynamic Island），平时是一颗安静的胶囊；音乐响起、AirPods 开盖、文件拖近或运行 Antigravity（`agy`）AI Agent 时，它会以错峰物理弹簧自然展开。空闲时自动摘除渲染，CPU 占用约 0%。

> [!NOTE]
> **歌词与天气默认关闭**：出于隐私考量，逐句歌词（多源引擎按需查询 AMLL TTML DB / `music.163.com` / LRCLIB，支持独立源开关）与天气/降水预报默认不会自动联网。首次使用如需开启，请**右键右下角系统托盘图标 → 设置 → 音乐与歌词 → 开启「显示逐句歌词」**（天气可在「天气与位置」页开启）。

## 亮点

- **Antigravity (AGY) 额度与上下文监控** — 同步展示 5 小时与 7 天双池额度及见底预估，支持多账号自定义短别名；内置零插件原生上下文窗口拆解（8 类 Token 占比、触顶 ETA 与外置预警微胶囊）及任务清单进度，纯本地只读解析、不联网、不读凭据、绝不展示邮箱
- **多源精准歌词与耳机自适应** — 单一主时间轴歌词引擎优先匹配社区 CC0 逐字词库 **AMLL TTML DB**，自动回落网易云逐字 `yrc`/`ytlrc` 与 ±3s 时长强锁的 **LRCLIB**（支持 MAD 锚点译文对齐与实时歌词源状态展示）；经硬件 VID/PID 与传输方式自动校准 AirPods 全系及主流蓝牙/有线耳机延迟（含自适应开关与一键归零），新连入非免提耳机自动切为默认输出
- **专属音乐与歌词动效** — **V7-A 字母磁吸重组**（标题到首句同字直飞、跨语种领航字弧顶 3D 翻面与四芒星芒）、**Alan Walker AW-2 极简手绘开场**、**B1 玫瑰彩窗间奏**（≥ 10 秒间奏收圆绽放十二瓣彩窗与双翼星光）、**R1 `×N` 重复回声**（完整兼容长歌词滚动态）、**纯音乐「圣殿光棱 / 琉璃圣光」** 与 **120fps 零分配指数平滑频谱律动**
- **AirPods 原生 BLE 卡片** — 开盖弹窗、左右耳与充电盒三栏电量（16 款原创 AirPods / Beats 图标）、系统蓝牙防串台校验、摘下自动暂停与 60 秒内戴回自动续播（开机静默不乱弹）
- **全岛 120fps+ 流体形态** — G3 连续曲率圆角、全岛 120fps+ 原生高刷（取消弹簧收尾半帧降频、频谱与 AGY 扫光满帧）、开机冷启分片卸载与顶部微胶囊流体舒展、单数字滚动时钟、无缝跑马灯；空闲自动停渲，CPU 约 0%
- **深 / 浅自适应** — 实时感知屏幕顶部背景明暗，浅底黑岛、深底白岛，不与标题栏融为一体
- **效率与系统感知** — 剪贴板历史（DPAPI 本地加密，左键回填 / 右键复制 / 拖出投放）、临时文件中转站（默认 5 小时可自定义）、摄像头 / 麦克风 / 定位分体隐私指示点、Win11 24H2/25H2 一键省电（支持低电量自动省电强关覆写）、U 盘与网络轻提示、多显示器定位与缩放
- **安全与可靠** — Ed25519 离线签名自动更新校验、Windows x64 / ARM64 原生构建支持、单实例跨进程唤醒、配置原子持久化与全屏游戏自动让位

## 与上游 IslandX 的主要差异

| 维度 | 上游 `fttawa/IslandX` | 本项目 `Miruku-H/Shima` |
|---|---|---|
| 核心动效与高刷 | G3 圆角、错峰弹簧、基础 Provider | 完整继承，并升级全岛 120fps+ 原生高刷、冷启异步分片与 120fps 零分配频谱平滑（空闲停渲 ~0% CPU） |
| 音乐与歌词 | 基础播放控制 | AMLL / 网易云 YRC / LRCLIB 多源逐字对时、主流耳机自动延迟校准与自动切输出，以及 V7-A / AW-2 / 玫瑰窗 / 回声 / 圣殿光棱五套专属动效 |
| Antigravity (AGY) | — | 内置 5h / 7d 双池额度监控、多账号别名，以及零插件原生上下文窗口、预警微胶囊与任务清单进度（本地只读） |
| AirPods | 基础支持 | 原生 BLE 三栏电量、OS 蓝牙连接防串台、入耳检测 60 秒自动续播与开机静默 |
| 外观与多屏 | 固定主题 | 实时深浅背景黑白自适应、多显示器定位策略、90% / 100% / 115% 缩放与暖米黄双语设置中心 |
| 效率、隐私与更新 | 基础卡片 | DPAPI 加密剪贴板、文件中转站、联网功能默认关闭、Ed25519 离线签名自动更新与 Windows ARM64 构建支持 |

## 界面

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-dark.png" width="420" alt="音乐播放（深色岛）" /><br/>
      <sub>音乐 · 深色岛</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-white.png" width="420" alt="音乐播放（浅色岛）" /><br/>
      <sub>音乐 · 浅色岛</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-rose-window.png" width="420" alt="B1 十二瓣玫瑰彩窗间奏" /><br/>
      <sub>B1 玫瑰彩窗间奏 · 双翼星光</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-instrumental-zh.png" width="420" alt="纯音乐 圣殿光棱 / 琉璃圣光" /><br/>
      <sub>纯音乐 · 圣殿光棱 / 琉璃圣光</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-kinetic-v7a.png" width="420" alt="V7-A 字母磁吸重组过渡动效" /><br/>
      <sub>V7-A 字母磁吸重组 · 跨语种星芒翻面</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/music-aw2-sketch.png" width="420" alt="Alan Walker 专属 AW-2 手绘墨迹开场" /><br/>
      <sub>Alan Walker · AW-2 极简手绘开场</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/airpods-dark.png" width="420" alt="AirPods 开盖卡片" /><br/>
      <sub>AirPods 开盖电量</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/clipboard-white.png" width="420" alt="剪贴板历史" /><br/>
      <sub>剪贴板历史</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-quota-dark.png" width="420" alt="Antigravity 额度" /><br/>
      <sub>AGY 双池额度</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-context-dark.png" width="420" alt="AGY 上下文窗口与任务清单进度（深色岛）" /><br/>
      <sub>AGY 上下文窗口与任务进度 · 深色岛</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/shima/agy-context-light.png" width="420" alt="AGY 上下文窗口与任务清单进度（浅色岛）" /><br/>
      <sub>AGY 上下文窗口与任务进度 · 浅色岛</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/shima/settings-general-zh.png" width="420" alt="暖米黄设置中心（中文）" /><br/>
      <sub>暖米黄设置中心 · 中 / 英实时切换</sub>
    </td>
  </tr>
</table>

## 快速开始

前往 [Releases](../../releases) 下载单文件程序，双击即可运行，无需安装 .NET 运行时（Windows 10 1809+ / Windows 11 x64；源码同步支持 ARM64 原生编译）。

从源码编译需要 **.NET 10 SDK**：

```powershell
dotnet build IslandX.slnx -c Release

# 自检
dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release -- --selftest

# 打包单文件（默认 x64；ARM64 可加 -Arch arm64）
.\tools\pack.ps1
```

## 交互

| 操作 | 行为 |
|---|---|
| 悬停 | 胶囊轻微呼吸放大 |
| 左键点击 | 展开 / 收起详情卡片 |
| 展开时钟 | 左侧显示本地时间和日期，右侧显示 UTC 偏移与系统时区。时区信息来自 Windows，无需定位 |
| 右键点击 | 底部视图工具栏，临时切换音乐 / 天气 / 时钟 / 电池 / AGY / 剪贴板 / 中转站 |
| 拖入文件 | 展开文件中转站暂存，随时拖出投放 |
| `Ctrl+Alt+I` | 全局展开 / 收起（可自定义） |
| `Ctrl+Alt+D` | 切换灵动点模式 |

## 隐私

- **核心本地处理 · 零遥测** — 核心数据均在本机处理，不收集、不上传任何个人信息；配置、剪贴板与中转站记录只留在本地
- **内容联网默认关闭 · Ed25519 签名匿名更新可关** — 逐句歌词（AMLL TTML DB / 网易云 / LRCLIB，支持单源开关）、降水预报与气象预警均默认关闭，需由用户显式开启（右键托盘图标 → 设置 → 音乐与歌词 / 天气与位置）；自动更新仅在启动时匿名查询经 Ed25519 离线签名的静态版本清单（零遥测、不上传任何设备标识），可在设置中随时关闭
- **剪贴板历史** — 剪贴板历史默认记录在本机（`%APPDATA%\IslandX\`），落盘文本经 Windows DPAPI 按当前用户加密；密码管理器标记为敏感 / 不入历史的内容会被跳过；可在设置中关闭该模块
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

### 贡献者

- [@the-snowpear](https://github.com/the-snowpear) — PR #4（AGY 零插件原生上下文窗口占用与任务清单进度）、PR #5（任务浮层弹性浮出动画与上下文预警外置微胶囊）
- [@fttawa](https://github.com/fttawa) — 上游 IslandX 原作者 · PR #6（Windows ARM64 原生构建与跨架构更新防护）

## 许可

[MIT](LICENSE) — 上游核心代码 © 2026 fttawa；本版本新增与修改部分 © 2026 Miruku-H

---

### ☕ 请我喝杯咖啡

如果 Shima 对你有帮助，欢迎用微信赞赏请我喝杯咖啡，都是自愿的，不影响任何功能使用。

<img src="wechat-reward.jpg" width="220" alt="微信赞赏码" />
