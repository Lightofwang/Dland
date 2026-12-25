# DLAND — Rust 重构实施计划

> 目标：将原基于 C# / `.NET 10` / WPF（单文件 ~189 MB）的 Shima 灵动岛重构为纯原生 **Rust + Win32 / DirectComposition** 应用 **DLAND**（目标单文件 `DLAND.exe` **5–10 MB**、空闲内存 **15–35 MB**、原生 **240fps+**），并内置**微信级截图、非破坏性矢量标注与桌面贴图**套件。

---

## 1. 已确认的设计决策

1. **命名与分支**：项目及二进制统一命名为 **DLAND**（`DLAND.exe`）；原 C# 源码完整保留在本地分支 `legacy-csharp`（commit `0c4ce6f`），`main` 转为干净的 Rust Workspace。
2. **模块取舍**：
   - **保留**：灵动岛核心体验、音乐与多源歌词、剪贴板/文件中转站、电源/省电、音量、隐私点、天气、USB/网络轻提示、**Antigravity (AGY) 额度与上下文监控**。
   - **移除**：**AirPods** 全套（BLE/图标/入耳检测）、**间奏玫瑰彩窗 / Rrharil / 歌手入场动画**、**SEP 插件系统**。
3. **设置 UI**：**方案 B — 按需懒加载 WebView2**（`dland-settings` 提供强类型 JSON-RPC 桥与暖米白 HTML 壳，关闭窗口即销毁释放内存）。
4. **技术栈**：官方 `windows` crate + D3D11 / Direct2D 1.1 / DirectWrite / DirectComposition / WIC + `regex-lite` + `serde` / `serde_json` + `thiserror`。禁止 UPX 加壳，使用 `opt-level = "z"`, `lto = "fat"`, `codegen-units = 1`, `strip = "symbols"`, `panic = "abort"`。

---

## 2. 架构分层

- **`dland-core`**（纯跨平台，无 Win32 依赖）：
  - `spring`：半隐式欧拉物理弹簧、错峰预设、0.3 反向打断衰减、减少动画过临界模式。
  - `squircle`：G3 七次多项式连续曲率圆角生成、`contains_point` 精确点击穿透判定、`150×22` 灵动点感应区。
  - `activity` / `scheduler`：`Resident + Transient` Split 仲裁器、精细槽位权重、2500ms 同级防抖、代号防过期、确定性时钟。
  - `hotkey`：全局热键解析（含独立 `F1–F24` / `PrintScreen` 与禁用裸字母/纯 Shift 安全约束）。
  - `toolbar`：右键工具栏排序/隐藏与遗留 ID 清洗（含 `screenshot` 与 `agy_quota`，剔除 `plugins`/`airpods`）。
  - `config`：原子写盘配置、`ScreenshotConfig`、旧版 `Shima/config.json` 兼容迁移（自动忽略 AirPods/Plugins，含 v1→v2 耳机歌词偏移一次性迁移）。
  - `annotation`：8 色微信调色盘、选区比例锁定/微调/工具栏智能翻转、非破坏性矢量标注模型、RDP+二次贝塞尔平滑、15° 吸附、无限 Undo/Redo 与序号自动重算。
  - `privacy_redact`：本地 OCR 敏感信息（手机号/邮箱/IPv4/API Key）识别并生成可编辑/可撤销模糊矩形。
  - `lyrics`：LRC / 网易云 YRC / AMLL TTML 解析、制作人与段落过滤、纯音乐识别、MAD 门禁跨源译文对齐。
  - `weather`：降水时间线解读、安全高亮区间、省市区县解析与预警等级。
  - `agy`：AGY 额度/上下文/任务清单模型与格式化工具（绝不存储邮箱、提示词或路径）。
  - `i18n`：中/英双语词典。
- **`dland-win32`**：单实例、托盘、全局热键（6s 实测验证）、全屏避让（含截图覆层豁免）、DPAPI、自启动、PerMonitorV2 显示器枚举。
- **`dland-render`**：D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition 240fps+ 透明渲染后端。
- **`dland-capture`**：DXGI Desktop Duplication 主路径（含 FP16 scRGB→sRGB HDR 色调映射与系统 SDR 白点读取）+ GDI 兜底、DWM/UIA 限深限时子控件吸边、独立逐屏覆层、15×15 放大镜与 `C` 取色、Direct2D 共享标注渲染与中文 IME 多行文字、WIC 导出 + `CF_DIBV5`/`PNG` 剪贴板读写 + Shell OLE 拖出、多实例置顶桌面贴图（`pin`）、离线 `Windows.Media.Ocr` + 零依赖纯 Rust QR 解码（`ocr`/`qr`）、一键隐私自动打码、滚动长截图自动拼接（`scrolling`）与一键美化套壳（`beautify`）。
- **`dland-providers`**：时钟、GSMTC 媒体与多源歌词、WASAPI 1024 点 FFT 频谱、剪贴板/文件中转站、电池/Win11 省电、音量、隐私点、天气、USB/网络/CapsLock、AGY 本地只读监控。
- **`dland-settings`**：按需懒加载 WebView2 宿主与 JSON-RPC 桥。
- **`dland-app`**：`DLAND.exe` 主入口、`PerMonitorV2` 清单与图标嵌入、`--version` / `--selftest`。

---

## 3. 里程碑

- **M0（已完成）**：归档 `legacy-csharp` 分支、建立 Workspace、完成 `dland-core` 全部纯逻辑模块与单元测试、脚手架其余 6 个 crate、配置 Rust CI。
- **M1（已完成）**：原生灵动岛 MVP（DirectComposition 240fps+ 主窗、G3 点击穿透、外圈亮度自适应、多屏居中、全屏避让、灵动点、悬停展开、右键工具栏、托盘、单实例、热键 6s 防截胡验证、滚动时钟、遗留配置导入）。
- **M2（已完成）**：微信级截图 & 标注核心（DXGI Desktop Duplication + GDI 兜底 + FP16 scRGB HDR 色调映射、DWM/UIA 子控件吸边、15×15 放大镜与 `C` 取色、全套非破坏性矢量标注 + 中文 IME 文字、Undo/Redo、WIC 导出 + `CF_DIBV5`/`PNG` 剪贴板复制、灵动岛缩略图联动胶囊与 OLE 拖出分享）。
- **M3（已完成）**：高阶截图套件（多实例置顶桌面贴图与剪贴板贴图、离线 `Windows.Media.Ocr` 与零依赖纯 Rust 二维码解码、一键隐私自动打码与选区自动触发、延时截图灵动岛倒计时、重复上次区域一键直出、滚动长截图防粘顶/防滚动条拼接、一键渐变阴影美化套壳）。
- **M4（已完成）**：Shima 经典模块迁移（GSMTC 音乐 / 多源歌词 AMLL TTML + LRCLIB + MAD 译文对齐 / GPU `CLSID_D2D1DirectionalBlur` 水平模糊氛围光 / 播放态 WASAPI Loopback 1024 点纯 Rust FFT 频谱 / 音频输出设备切换、DPAPI `shelf.bin` 剪贴板与文件中转站、电池/Win11 节能模式、音量滚轮 HUD、麦克风/摄像头灵动岛内隐私点、默认关闭的 Open-Meteo 天气与降水图、U 盘/网络/CapsLock 轻提示、按需懒加载 WebView2 + 暖米白原生 D2D 兜底设置中心）。
- **M5（当前已完成）**：AGY 本地只读监控完整迁移（零外部 crate：多源 `quota-samples.json`/`account-timeline.json` 合并、纯 Rust Protobuf `gen_metadata` / `update_steps` 解码 + Hamilton 占比分摊、系统内置 `winsqlite3.dll` 只读探测、Direct2D 展开卡片与运行/低配额胶囊、设置中心三态开关）、主窗与设置窗嵌入式新图标绑定、动画零卡顿调优（实测 `DLAND.exe` **~1.20 MB** 单文件），以及 GitHub Release 双产物发布管线（单文件便携 EXE + Portable ZIP + Inno Setup 安装包 + `SHA256SUMS.txt`）。
