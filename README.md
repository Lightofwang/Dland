<div align="center">

<img src="assets/app-icon.png" width="76" height="76" alt="DLAND" />

# DLAND

**基于 Rust + 原生 Win32 / DirectComposition 重构的轻量 Windows 桌面灵动岛与微信级截图工具**

</div>

---

DLAND 是对 [Shima](https://github.com/Miruku-H/Shima)（衍生自 [fttawa/IslandX](https://github.com/fttawa/IslandX)，MIT）的 **Rust 原生重构版本**，核心目标是将单文件可执行包从约 **189 MB**（`.NET 10` 自包含 WPF）压降至 **5–10 MB**，并内置**微信级截图、非破坏性矢量标注与桌面贴图**能力。

> 原版 C# / WPF 完整源码已保留在本地分支 `legacy-csharp`，供重构阶段逐项核对细节。

## 重构取舍

| 维度 | 决策 |
|---|---|
| 运行时与渲染 | Rust + 官方 `windows` crate + D3D11 / Direct2D 1.1 / DirectWrite / DirectComposition（零 Skia / 零运行时解压） |
| 实测体积与性能 | 单文件 `DLAND.exe` **~1.20 MB**（相比原版 ~189 MB 缩减 **99.4%**，禁止 UPX）、空闲 CPU **~0%**、原生 **240fps+** |
| **保留模块** | 灵动岛核心（G3 圆角 / 错峰弹簧 / Split / 多屏 / 全屏避让 / 全局热键）、音乐与多源歌词、剪贴板与文件中转站、电源/省电、音量、隐私点、天气、USB/网络轻提示、**Antigravity (AGY) 本地只读额度与上下文监控** |
| **新增核心** | 微信级截图与非破坏性矢量标注（DXGI 捕获、HDR 色调映射、UIA 吸边、放大镜/取色器、矩形/椭圆/箭头/画笔/荧光笔/中文 IME 文字/马赛克&模糊/序号标/撤销重做、桌面贴图、离线 OCR/二维码、一键隐私自动打码、滚动长截图、延时截图、灵动岛联动） |
| **彻底移除** | **AirPods**（BLE/图标/入耳检测）、**间奏玫瑰彩窗 / Rrharil / 歌手入场动画**、**SEP 插件系统** |
| **设置中心 UI** | 按需懒加载系统内置 **WebView2** + 暖米白宣纸风原生 Direct2D 兜底（关闭即释放 0 MB 内存） |

## Workspace 结构

```text
Cargo.toml
crates/
├─ dland-core/       # 纯跨平台领域内核（无 Win32 依赖，Linux/Windows 双端 cargo test）
├─ dland-win32/      # Win32 底层封装（单实例、托盘、热键、全屏避让、DPAPI、DPI、自启动）
├─ dland-render/     # D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition 渲染后端
├─ dland-capture/    # 截图引擎（DXGI/GDI、HDR 色调映射、吸边、标注覆层、贴图、OCR、长截图）
├─ dland-providers/  # 数据源 Provider（时钟、媒体/歌词/WASAPI、剪贴板、电源、天气、隐私点、AGY）
├─ dland-settings/   # 按需懒加载 WebView2 + 原生 Direct2D 设置宿主与强类型 JSON-RPC 桥
└─ dland-app/        # 入口程序（产出 DLAND.exe，嵌入全新 app.ico 与 PerMonitorV2 清单）
```

## 开发与发布

```bash
# 格式化检查
cargo fmt --all -- --check

# 静态检查（零警告）
cargo clippy --workspace --all-targets -- -D warnings

# 运行纯逻辑与模块单元测试
cargo test --workspace

# 运行自检
cargo run --bin DLAND -- --selftest

# 在 Linux 上交叉校验 Windows x64 编译
cargo check --workspace --target x86_64-pc-windows-msvc

# Windows 下构建最小体积 Release 单文件
cargo build --release --bin DLAND
```

发布双产物（通过推送 `v*` tag 或手动触发 `.github/workflows/release.yml` 自动生成）：
- `DLAND-<ver>-win-x64.exe`：单文件绿色便携版（直接双击运行）
- `DLAND-<ver>-win-x64-portable.zip`：绿色压缩包（含 `DLAND.exe`、`README.md`、`LICENSE`）
- `DLAND-<ver>-win-x64-setup.exe`：基于 [assets/installer.iss](assets/installer.iss) 的免 UAC 用户级 Inno Setup 安装包
- `SHA256SUMS.txt`：全部产物的 SHA-256 校验清单

## 路线图进度

| 阶段 | 状态 | 内容 |
|---|---|---|
| **M0** | ✅ 已完成 | `legacy-csharp` 分支归档、Cargo Workspace、完整 `dland-core` 纯逻辑与单测、平台 Crate 脚手架、Rust CI |
| **M1** | ✅ 已完成 | DirectComposition 240fps+ 灵动岛主窗、G3 轮廓点击穿透、外圈亮度自适应、多屏居中、全屏避让、托盘、单实例、热键 6s 防截胡验证、滚动时钟 |
| **M2** | ✅ 已完成 | DXGI + GDI 兜底 + FP16 HDR 色调映射、DWM/UIA 吸边、15×15 放大镜与 `C` 取色、全套微信级矢量标注与中文 IME、WIC/`CF_DIBV5`+`PNG` 复制、灵动岛缩略图胶囊与 OLE 拖出 |
| **M3** | ✅ 已完成 | 桌面贴图（含剪贴板贴图）、离线 `Windows.Media.Ocr` & 纯 Rust 二维码、一键隐私自动打码、延时截图灵动岛倒计时、重复上次区域、滚动长截图、一键美化套壳 |
| **M4** | ✅ 已完成 | 音乐与多源歌词（GPU 水平模糊）、纯 Rust 1024 点 FFT / WASAPI 频谱与输出切换、DPAPI 剪贴板/文件中转站、电池/Win11 省电、音量、岛内隐私点、默认关闭天气、U 盘/网络/CapsLock、按需懒加载 WebView2 + 暖米白原生兜底设置中心 |
| **M5** | ✅ 已完成 | AGY 本地只读监控（零外部 crate：`winsqlite3.dll` + 纯 Rust Protobuf + 多源配额合并 + 展开态 D2D 卡片）、原生新图标窗口绑定、动画丝滑度调优与双产物自动发布管线 |

## 许可与致谢

[MIT](LICENSE) — 感谢上游 [fttawa/IslandX](https://github.com/fttawa/IslandX) 与 [Miruku-H/Shima](https://github.com/Miruku-H/Shima) 奠定的架构与交互设计。
