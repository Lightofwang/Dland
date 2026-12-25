# DLAND 设计笔记

> 本文记录 **DLAND**（Rust + Win32 / DirectComposition 原生重构版）的核心架构取舍、渲染与交互设计原则，以及相对原 C#/WPF 实现的结构性演进。
>
> 阶段规划与进度见 [PLAN.md](PLAN.md)；项目概览与构建方式见 [README.md](../README.md)。原 C# 参考实现完整归档于本地分支 `legacy-csharp`（commit `0c4ce6f`）。

---

## 1. 为什么用 Rust + Win32 / DirectComposition 重写

原 C# / `.NET 10` / WPF 实现打包为自包含单文件时体积接近 200 MB，且 WPF 分层窗口（Layered Window）每帧需经渲染线程拷贝表面再提交 DWM，存在约 5 ms 的固定呈现开销，帧率上限被卡在 ~200 fps，空闲内存也受 .NET 运行时与 WPF 托管堆牵制。

DLAND 的重构目标是彻底消除中间框架层：

| 维度 | 原 C# / WPF | DLAND（Rust 原生） |
|---|---|---|
| 打包产物 | ~189 MB 自包含单文件 | 目标 **5–10 MB** 纯原生 `DLAND.exe`（禁止 UPX 加壳） |
| 空闲内存 | 受 .NET GC 与 WPF 视觉树影响 | 目标 **15–35 MB**，空闲态纯阻塞消息循环（0 轮询） |
| 呈现管线 | WPF Layered Window | **D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition** |
| 刷新率与同步 | 帧回调分频（上限 ~200 fps） | **DXGI Waitable SwapChain**，原生跟随显示器 **240fps+** |
| 设置界面 | 常驻 WPF 窗口体系 | **方案 B：按需懒加载 WebView2**（关闭即销毁，日常 0 内存） |
| 体积优化配置 | `.NET` PublishSingleFile | `opt-level = "z"`, `lto = "fat"`, `codegen-units = 1`, `strip = "symbols"`, `panic = "abort"` |

---

## 2. 模块取舍与边界

DLAND 延续了灵动岛克制、纯黑/自适应高对比胶囊的交互美学，同时按目标场景明确裁剪与新增了模块：

- **保留并原生重写**：灵动岛核心形变与仲裁器、滚轮时钟、音乐与多源歌词 / WASAPI 频谱、剪贴板与文件中转站（DPAPI 加密）、电池与省电、音量、麦克风/摄像头隐私点、降水预报与气象预警、U 盘 / 网络 / CapsLock 轻提示，以及 **Antigravity (AGY) 额度与上下文只读监控**。
- **明确移除**：
  - 全部蓝牙耳机专属（原 AirPods）弹窗、电量图标与入耳检测逻辑；
  - 音乐间奏彩窗（Rrharil）与歌手入场特效；
  - 第三方插件（SEP）加载框架。
- **全新核心套件（M2–M3）**：内置微信级截图、非破坏性矢量标注（箭头/矩形/椭圆/马赛克/高亮/序号/中文 IME 文字）、桌面贴图、离线 OCR/二维码、一键隐私自动打码与滚动长截图。

---

## 3. Workspace 分层与职责

仓库采用严格的无环分层 Workspace，将所有可跨平台验证的纯算法与状态机沉淀到 `dland-core`（在 Linux 与 Windows 下均可全量跑单元测试）：

- [`crates/dland-core`](../crates/dland-core)：纯跨平台核心（零 Win32 依赖）—— 物理弹簧 `spring`、G3 连续曲率圆角 `squircle`、活动仲裁器 `scheduler`、灵动岛状态机 `island_state`、滚轮时钟 `rolling_clock`、外圈亮度迟滞 `contrast`、多屏居中 `centering`、热键解析与 6s 校验状态机 `hotkey`、右键工具栏清洗 `toolbar`、原子配置与旧版迁移 `config`、截图矢量标注模型 `annotation`、隐私正则脱敏 `privacy_redact`、歌词解析 `lyrics`、天气解读 `weather`、AGY 模型 `agy` 与双语词典 `i18n`。
- [`crates/dland-win32`](../crates/dland-win32)：Win32 系统集成层 —— 单实例互斥体与激活广播 `single_instance`、托盘图标与 `TPM_RETURNCMD` 双语菜单 `tray`、全局热键与 6s 防截胡管理器 `hotkey`、窗口点击穿透区域 `region`、全屏避让与前台钩子 `fullscreen`、GDI 外圈背景采样 `backdrop`、PerMonitorV2 显示器枚举 `dpi`、开机自启 `autostart` 与用户级 DPAPI 加密 `dpapi`。
- [`crates/dland-render`](../crates/dland-render)：D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition 透明渲染后端（`dcomp_backend` / `d2d_draw`），负责 G3 几何构建、字体回退、文字测量裁剪、GPU 水平模糊、8 段频谱与 M4 展开态视图及设备丢失自动重建。
- [`crates/dland-providers`](../crates/dland-providers)：数据源层 —— 本地时钟 `clock`、GSMTC 媒体/多源歌词/1024 点 WASAPI FFT `media`、DPAPI 剪贴板与文件中转站 `clipboard`、电源/Win11 节能 `power`、音量与输出切换 `volume`、隐私点 `privacy`、默认关闭天气 `weather`、U 盘 `usb` / 网络 `network` / 锁定键 `side_alerts`、WinHTTP 客户端 `http`，以及零依赖本地只读 AGY 监控 `agy_monitor`。
- [`crates/dland-capture`](../crates/dland-capture)：微信级截图、标注渲染、桌面贴图、离线 OCR/二维码、滚动长截图与美化套壳套件。
- [`crates/dland-settings`](../crates/dland-settings)：按需懒加载 WebView2 + 暖米白原生 D2D 兜底设置中心宿主（`webview2_host`）与强类型 JSON-RPC 桥。
- [`crates/dland-app`](../crates/dland-app)：`DLAND.exe` 主入口、消息循环、无重入 `IslandHost` 宿主、资源清单嵌入（`build.rs`）与 `--version` / `--selftest` 诊断接口。

---

## 4. 核心渲染与动效设计

### 4.1 G3 连续曲率圆角（Squircle）

普通圆角在直线与圆弧交接处存在二阶导（曲率）突变，视觉上容易看到生硬的接缝。DLAND 在 [`crates/dland-core/src/squircle.rs`](../crates/dland-core/src/squircle.rs) 中实现 **G3 七次多项式连续曲率圆角**：每个角由「七次多项式混合段 → 真圆弧 → 镜像混合段」三段组成，保证位置、切线、曲率及曲率变化率连续，同时提供纯数学的 `contains_point` 命中测试，用于与渲染几何完全一致的点击判定。

### 4.2 错峰物理弹簧与打断衰减

[`crates/dland-core/src/spring.rs`](../crates/dland-core/src/spring.rs) 与 [`crates/dland-core/src/island_state.rs`](../crates/dland-core/src/island_state.rs) 采用半隐式欧拉物理弹簧，并针对形变方向刻意错开宽、高、圆角三组刚度与阻尼参数：

- **展开（变大）**：宽度先冲出，高度略晚跟上，呈现液态铺开手感；
- **收起（变小）**：高度先收回，宽度后收拢，避免中途出现瘦高方块；
- **反向打断衰减**：当形变尚未结束即切向反方向时，将反向动量衰减至 `0.3×`（而非硬清零造成速度断层），显著缩短掉头延迟；
- **减少动画模式**：实时读取系统 `SPI_GETCLIENTAREAANIMATION`（并在 `WM_SETTINGCHANGE` 时刷新），开启时切换为无过冲的过临界阻尼模式，尊重系统无障碍设置。

### 4.3 Waitable SwapChain 零空转帧循环

[`crates/dland-app/src/island_window.rs`](../crates/dland-app/src/island_window.rs) 将主循环分为两种状态：

1. **动画活跃态**：使用 `DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT` 获取帧等待句柄，通过 `MsgWaitForMultipleObjectsEx(..., QS_ALLINPUT, MWMO_INPUTAVAILABLE)` 同时等待下一帧 VSync 信号与窗口消息，做到高刷屏 240fps+ 零撕裂、零忙等；
2. **静止空闲态**：不挂载高频定时器，直接退回纯阻塞 `GetMessageW`，空闲 CPU 占用趋近于 0%。

渲染层对 `DXGI_ERROR_DEVICE_REMOVED` / `DXGI_ERROR_DEVICE_RESET` 返回 `RenderError::DeviceLost`，由主窗口自动重建 `DCompRenderer` 并重绘当前帧；图标字体在 Windows 11 优先使用 `Segoe Fluent Icons`，Windows 10 自动回退至 `Segoe MDL2 Assets`。

---

## 5. 透明窗口点击穿透与悬停稳定

DirectComposition 透明窗口配合 `WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` 创建，为避免透明区域吞掉下方应用的点击：

- **双层穿透保障**：[`crates/dland-win32/src/region.rs`](../crates/dland-win32/src/region.rs) 按当前 G3 轮廓、分裂圆、右键工具栏及两者间的悬停桥接区动态合成并调用 `SetWindowRgn`，从窗口管理器层直接放行岛外点击；同时 `WM_NCHITTEST` 对岛外返回 `HTTRANSPARENT`；
- **灵动点感应区**：处于细横条（Dot）态时，扩展 `150×22` DIP 感应矩形，确保鼠标移向屏幕顶部中央即可轻松唤醒；
- **150 ms 离焦宽限 + 桥接区**：鼠标从主岛移向右键工具栏或分裂圆时，通过 `HoverBridge` 几何与 `150 ms` 延迟收起定时器防止抖动误关。

---

## 6. 外圈亮度自适应（Auto 主题）

当表面外观设为 `Auto` 时，[`crates/dland-win32/src/backdrop.rs`](../crates/dland-win32/src/backdrop.rs) 通过可复用的 GDI DIB 缓冲（`GetDC` / `CreateDIBSection` / `BitBlt` 32-bit BGRA8）严格采样岛体**外围一圈**（[`compute_outer_strips`](../crates/dland-core/src/contrast.rs) 避开岛体自身矩形）的 Rec.709 感知亮度：

- **防自激振荡**：采样带与岛体保留间隔且在显示器边界内裁剪，切换深浅外观时不会采到岛体自身造成循环闪烁；
- **迟滞与防抖**：[`crates/dland-core/src/contrast.rs`](../crates/dland-core/src/contrast.rs) 采用双阈值迟滞 + 连续采样确认机制，稳态按 `900 ms` 低频采样，检测到跨阈值趋势时临时切入 `180 ms` 快速确认，既防闪烁又响应迅速；
- **HDR 扩展**：`R16G16B16A16_FLOAT`（scRGB → sRGB，SDR 白点 = 255）色调映射算法已先在 [`crates/dland-capture`](../crates/dland-capture) 中实现，供 M2 DXGI 截图路径及后续可选 DXGI 采样升级复用。

---

## 7. 宿主无重入与托盘健壮性

Win32 消息分发存在同步重入风险（例如 `SetWindowPos`、`ShowWindow`、`TrackPopupMenuEx` 内部嵌套派发 `WM_*`）。[`crates/dland-app/src/island_window.rs`](../crates/dland-app/src/island_window.rs) 采用 **`PendingActions` 延迟执行模式**：

- 所有 `wnd_proc` 分支仅在短作用域内 `try_borrow_mut()` 更新内存状态并收集待执行的 Win32 操作（移动窗口、更新区域、启停定时器、显隐、打开托盘菜单）；
- 释放 `RefCell` 借用后再由 `IslandHost::execute_actions` 统一执行 Win32 API，彻底杜绝 `RefCell` 重入 panic；
- 托盘右键菜单使用临时宿主窗 + `TPM_RETURNCMD` 同步返回命令 ID，不依赖 `WM_COMMAND` 回调，且监听 `TaskbarCreated` 广播，在 `explorer.exe` 重启后自动恢复托盘图标。

---

## 8. 全局热键安全与 6 秒防截胡验证

Windows 上 `RegisterHotKey` 成功并不代表按键一定能送达应用——输入法、聊天软件或游戏覆层可能通过 `WH_KEYBOARD_LL` 低级钩子在系统派发前静默吞掉按键。

DLAND 在 [`crates/dland-core/src/hotkey.rs`](../crates/dland-core/src/hotkey.rs) 与 [`crates/dland-win32/src/hotkey.rs`](../crates/dland-win32/src/hotkey.rs) 中实现两道防线：

1. **语法安全门禁**：拒绝裸字母/数字与纯 `Shift+*` 绑定以防劫持日常打字；为截图体验单独放行独立 `F1–F24` 与 `PrintScreen`；所有注册强制附加 `MOD_NOREPEAT`；
2. **6 秒实测防截胡验证**：通过托盘菜单「验证快捷键 6s」（以及后续 M4 设置中心改键）触发 `begin_verification`，注册候选热键并在岛体提示用户 6 秒内实际按下一次：
   - 6 秒内收到对应 `WM_HOTKEY` → 消费本次按键不误触业务动作，确认无钩子截胡并落盘新绑定；
   - 6 秒超时未收到 → 自动回滚至先前绑定并提示超时，避免用户配出"看似生效却按不动"的死快捷键。

---

## 9. 配置可靠性与旧版迁移

[`crates/dland-core/src/config.rs`](../crates/dland-core/src/config.rs) 与 [`crates/dland-app/src/config_paths.rs`](../crates/dland-app/src/config_paths.rs) 遵循以下数据安全原则：

- **原子写盘**：先写同目录隐藏临时文件并 `sync_all()`，再原子 `rename` 覆盖目标 `config.json`，防止断电或崩溃留下半截配置；
- **损坏只读保护**：若现有 `config.json` 语法损坏无法解析，启动时自动回退内存默认配置并进入 `config_read_only` 模式，绝不静默覆盖用户的原文件；
- **平滑导入旧配置**：首次运行若不存在 DLAND 配置而存在旧版 `Shima/config.json`，自动剔除 UTF-8 BOM、宽容解析枚举与越界数值、清洗已移除模块的工具栏 ID，并一次性迁移耳机歌词偏移校准版本。

---

## 10. 完整功能架构（M2–M5 已全部实现）

- **M2 截图与非破坏性标注（`dland-capture`）**：
  - 捕获管线：[`dxgi.rs`](../crates/dland-capture/src/dxgi.rs) 优先通过 `IDXGIOutput5::DuplicateOutput1` 获取 `R16G16B16A16_FLOAT`（配合 `DisplayConfigGetDeviceInfo` 读取系统 SDR 白点并映射到精确 `255`）或 `B8G8R8A8_UNORM`，对空首帧自动重试、对旋转屏及受限环境自动回退到无泄漏 GDI `BitBlt`；
  - 窗口与控件吸边：[`uia_snap.rs`](../crates/dland-capture/src/uia_snap.rs) 在弹出覆层前采集 DWM 扩展边框窗口列表（过滤透明/零透明度分层窗），并以限深/限量/限时（4 层 / 120 控件 / 25ms）`ControlViewWalker` BFS 缓存 UI Automation 子控件边界；
  - 逐屏无缩放覆层与中文 IME：[`overlay.rs`](../crates/dland-capture/src/overlay.rs) 与 [`text_input.rs`](../crates/dland-capture/src/text_input.rs) 每块显示器独立创建 `WS_POPUP` + 96 DPI 1:1 物理像素 Direct2D 渲染目标，内置 15×15 放大镜（`C` 取色、`Tab` 切换 HEX/RGB/HSL）、浮动工具栏、8 色微信调色盘、非破坏性马赛克/矢量标注与完整多行 `WM_IME_*` 候选窗锚定；
  - 导出与灵动岛联动：[`d2d_annot.rs`](../crates/dland-capture/src/d2d_annot.rs) 与 [`export.rs`](../crates/dland-capture/src/export.rs) 复用同一套 Direct2D/DirectWrite 绘制管线通过 WIC 离线合成，写入 `CF_DIBV5` + `PNG` 双格式剪贴板，并在灵动岛弹出带等比圆角缩略图的联动胶囊，支持按住直接通过 Win32 Shell `SHDoDragDrop`（`CF_HDROP`）拖出分享。
- **M3 高阶截图套件（`dland-capture` + `dland-app` + `dland-win32`）**：
  - 桌面贴图：[`pin.rs`](../crates/dland-capture/src/pin.rs) 提供多实例置顶无边框 D2D 贴图窗（左键拖动、滚轮 `0.2×–5×` 缩放、`Ctrl+滚轮` 不透明度、`Ctrl+C`/`Ctrl+S`、双击/`Esc` 关闭、可逆美化套壳右键菜单），同时支持 `read_image_from_clipboard`（PNG / `CF_DIBV5` / `CF_DIB`）一键剪贴板贴图；
  - 离线 OCR、二维码与隐私打码：[`ocr.rs`](../crates/dland-capture/src/ocr.rs) 在独立 MTA 工作线程（`RoInitialize(RO_INIT_MULTITHREADED)`）调用系统内置 `Windows.Media.Ocr` 避免 STA 死锁，[`qr.rs`](../crates/dland-capture/src/qr.rs) 提供零依赖纯 Rust ISO/IEC 18004（V1–V10 + GF(256) Reed-Solomon）离线二维码解码，并联动 `dland_core::privacy_redact` 生成可撤销/可拖拽的隐私模糊块；
  - 滚动长截图、美化套壳与灵动岛协同：[`scrolling.rs`](../crates/dland-capture/src/scrolling.rs) 自动剔除右侧滚动条与粘顶/粘底栏位并拼接至 `16384px` 上限；[`beautify.rs`](../crates/dland-capture/src/beautify.rs) 纯跨平台合成 4 套渐变背景、柔化投影与圆角窗口顶栏；[`island_window.rs`](../crates/dland-app/src/island_window.rs) 全面接入延时截图灵动岛倒计时与重复上次区域一键直出。
- **M4 经典模块（`dland-providers` + `dland-render` + `dland-win32`）与按需设置中心（`dland-settings`）**：
  - 音乐、歌词与 1024 点 FFT 频谱：[`media.rs`](../crates/dland-providers/src/media.rs) 在独立 MTA 线程读取 GSMTC 会话/封面（WIC 缩略与主色调提取）及播控，仅在播放态且开启律动时激活 WASAPI Loopback 驱动纯 Rust 1024 点 Radix-2 FFT 8 段频谱（暂停/空闲自动释放 `IAudioClient` 并阻塞在 `Condvar` 保持 0% CPU）；在线歌词（LRCLIB / AMLL TTML + MAD 译文对齐）严格默认关闭；[`d2d_draw.rs`](../crates/dland-render/src/d2d_draw.rs) 使用 GPU `CLSID_D2D1DirectionalBlur` 绘制专辑封面水平模糊氛围光；
  - DPAPI 剪贴板与文件中转站：[`dpapi.rs`](../crates/dland-win32/src/dpapi.rs) 与 [`clipboard.rs`](../crates/dland-providers/src/clipboard.rs) 监听 `WM_CLIPBOARDUPDATE` 并通过 `GetClipboardSequenceNumber` 抑制自身写回循环，以本机用户 DPAPI（`CRYPTPROTECT_UI_FORBIDDEN`）原子加密落盘 `%LOCALAPPDATA%\DLAND\shelf.bin`，支持置顶、删除、保留策略与一键恢复/打开；
  - 系统状态与默认关闭天气：[`power.rs`](../crates/dland-providers/src/power.rs)（含 Win11 节能模式）、[`volume.rs`](../crates/dland-providers/src/volume.rs)（滚轮调音 HUD 与音频输出设备枚举/切换）、[`privacy.rs`](../crates/dland-providers/src/privacy.rs)（麦克风橙点/摄像头绿点绘于灵动岛内）、[`usb.rs`](../crates/dland-providers/src/usb.rs) / [`network.rs`](../crates/dland-providers/src/network.rs) / [`side_alerts.rs`](../crates/dland-providers/src/side_alerts.rs)，以及严格默认零联网的 [`weather.rs`](../crates/dland-providers/src/weather.rs)（WinHTTP + Open-Meteo 降水图）；
  - 按需懒加载设置中心（方案 B）：[`webview2_host.rs`](../crates/dland-settings/src/webview2_host.rs) 关闭态不创建窗口不加载运行时（0 MB 后台占用）；打开时动态加载 `WebView2Loader.dll` 承载暖米白 [`settings.html`](../crates/dland-settings/assets/settings.html) SPA，若独立单文件 `DLAND.exe` 旁无 `WebView2Loader.dll` 则无缝降级为同款暖米白原生 Direct2D 交互设置窗，统一经 [`handle_rpc_with_effects`](../crates/dland-settings/src/lib.rs) 实时生效。
- **M5 AGY 监控（`dland-providers` + `dland-render` + `dland-settings`）与双产物发布**：
  - 零外部依赖本地只读监控：[`agy_monitor.rs`](../crates/dland-providers/src/agy_monitor.rs) 在节流后台线程中合并读取 `shima-quota-sync` 与 `agy-powertools` 的 `quota-samples.json` / `account-timeline.json`（支持 5h/7d 双池、离线过期恢复推算与不透明加盐哈希账号键），并通过 Windows 系统内置 `winsqlite3.dll`（`SQLITE_OPEN_READONLY` + `PRAGMA query_only=ON`）配合纯 Rust Protobuf 线缆解码器解析 `gen_metadata.data`（模型名、Usage 与 Hamilton 最大余额分摊上下文拆解）与 `steps`（`update_steps` 任务清单计数），绝不落盘或展示用户邮箱、提示词与本机敏感路径；
  - 展开态 Direct2D 监控卡片与运行/低配额胶囊：[`d2d_draw.rs`](../crates/dland-render/src/d2d_draw.rs) 新增 `draw_expanded_agy` 绘制双池进度条、多分类彩色上下文分段条与速率/压缩标记；主窗与设置窗均绑定嵌入式全新 `assets/app.ico`；
  - 双产物自动发布：[`release.yml`](../.github/workflows/release.yml) 与 [`assets/installer.iss`](../assets/installer.iss) 在推送 `v*` 标签或手动触发时自动完成格式化/Clippy/单测/5 MB 体积门禁与 `--selftest`，产出单文件便携 `DLAND.exe`、Portable ZIP、免 UAC 用户级 Inno Setup 安装包与 `SHA256SUMS.txt`。
