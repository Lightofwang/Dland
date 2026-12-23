# 参与贡献 · Contributing to DLAND

欢迎参与 **DLAND**（基于 Rust + Win32 / Direct3D 11 / Direct2D 1.1 / DirectWrite / DirectComposition 的原生 Windows 灵动岛与微信级截图工具）的开发！本文档说明协作流程、本地验证命令、目录结构与工程红线。

---

## 1. 协作流程

1. 从 `main` 切出特性或修复分支（例如 `feat/m2-dxgi-capture` 或 `fix/hover-bridge`）。
2. 完成修改并确保本地格式检查、Clippy、单元测试、自检与 Windows 目标交叉检查全部 **0 Error / 0 Warning**。
3. 每个开发里程碑完成后，必须使用 **`milestone-qa-auditor`** 技能执行对抗性 QA 验收；仅当 `P0` 与 `P1` 缺陷清零并复审为 `PASS` 后，才允许进入下一个里程碑。

---

## 2. 本地环境与必跑检查

- Rust 工具链：stable（`edition = "2024"`），组件包含 `rustfmt` 与 `clippy`
- Windows 交叉检查目标（Linux/macOS 开发机可选安装）：`rustup target add x86_64-pc-windows-msvc`
- Windows 运行环境：Windows 10（1809+）/ Windows 11 x64 或 ARM64

提 PR 或里程碑验收前请依次运行：

```bash
# 1. 代码格式检查
cargo fmt --all -- --check

# 2. 全工作区 Clippy 严格检查（零警告）
cargo clippy --workspace --all-targets -- -D warnings

# 3. 全部单元测试
cargo test --workspace

# 4. 启动自检与版本验证
cargo run --bin DLAND -- --version
cargo run --bin DLAND -- --selftest

# 5. Windows 目标交叉检查与 Clippy（零警告）
cargo check --workspace --target x86_64-pc-windows-msvc
cargo clippy --workspace --target x86_64-pc-windows-msvc -- -D warnings
```

Windows 下额外执行 Release 单文件构建与体积检查：

```powershell
cargo build --release --bin DLAND
.\target\release\DLAND.exe --version
.\target\release\DLAND.exe --selftest
```

---

## 3. 核心工程红线

1. **轻量原生零膨胀**：
   - 保持 Release 单文件体积精简（目标 ~5–10 MB），绝不引入 Skia、Electron、OpenSSL、全量 Unicode `regex` 或 UPX 压缩壳。
2. **静止 0% CPU**：
   - 动画仅在活跃期间通过 waitable swapchain（`IDXGISwapChain2` + `MsgWaitForMultipleObjectsEx`）随屏幕原生刷新率驱动，静止后立即退回阻塞式 `GetMessageW`。
3. **纯本地、零遥测、保护隐私**：
   - 不上传任何用户数据；联网能力（歌词、天气）默认关闭。
   - AGY 监控仅以只读方式解析本地计数与池状态，绝不存储或展示邮箱、凭据与对话正文。
4. **范围边界**：
   - 已永久移除 **AirPods**、**间奏玫瑰彩窗** 及 **SEP 插件系统**，请勿在代码、文档、CI 或配置模板中重新引入。
5. **配置防覆盖与双语同步**：
   - `DLAND/config.json` 若存在但损坏/不可读，必须进入只读保护模式（`is_read_only = true`），绝不覆写用户原文件；读取旧版 `Shima/config.json` 时严格只读导入。
   - 所有面向用户的可见文案须同时提供简体中文与英文。

---

## 4. Workspace 目录速查

| Crate / 路径 | 职责 |
|---|---|
| `crates/dland-core` | 纯跨平台领域引擎（弹簧物理、G3 超椭圆、活动调度、滚动时钟、截图矢量标注、隐私打码、歌词/天气/AGY 解析、配置迁移、双语） |
| `crates/dland-win32` | Win32 平台层（单实例、PerMonitorV2 DPI、全屏让位、全局热键与 6s 校验、自启动、托盘、外环对比度采样、OS 级 `SetWindowRgn` 点击穿透） |
| `crates/dland-render` | D3D11 + Direct2D 1.1 + DirectWrite + DirectComposition 硬件渲染与 waitable swapchain |
| `crates/dland-capture` | 截图状态机、HDR scRGB 色调映射、DXGI/GDI 捕获、贴图、OCR 与长截图（M2/M3） |
| `crates/dland-providers` | 时钟及系统信息提供者（M1 已接入时钟；M4–M5 接入媒体、音量、电量、隐私点、天气、AGY） |
| `crates/dland-settings` | 按需懒加载 WebView2 设置中心（暖米黄宣纸 UI 壳与 JSON-RPC 桥接，M4） |
| `crates/dland-app` | `DLAND.exe` 主入口、窗口宿主、事件循环、`build.rs` 资源嵌入（图标/清单） |

---

## 5. 许可协议

向本仓库提交的代码贡献与项目一致，按 [MIT License](LICENSE) 开源发布。
