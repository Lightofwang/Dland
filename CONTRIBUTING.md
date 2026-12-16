# 参与贡献 · Contributing to Shima

欢迎一起打磨 **Shima**！本文档说明标准的 PR 协作流程、本地验证命令、代码落点与必须遵守的工程红线。

---

## 1. 协作流程（Fork + Pull Request）

1. 在 GitHub 右上角 **Fork** 本仓库（`Miruku-H/Shima`）到你的账号下。
2. 从 `main` 切出清晰的特性或修复分支，例如 `feat/agy-context-window` 或 `fix/media-resume`。
3. 完成修改并确保本地编译与全部自检通过。
4. 向 `Miruku-H/Shima` 的 `main` 提交 **Pull Request**（若对应某个 Issue，请在描述中写 `Closes #<编号>`）。
5. 仓库的 CI（`.github/workflows/ci.yml`）会在 `windows-latest` 上自动执行 Release 构建与全套回归测试；审核通过后由维护者以 Squash & Merge 合并。

> **关于版本号与发版**：功能 PR 请**不要**修改 `src/Shima.App/Shima.App.csproj` 中的 `<Version>`、`docs/CHANGELOG.md` 的发版小节、`site/update.json` 或打 `v*` 标签。版本号升级、GitHub Release 与官网部署由维护者统一完成。

---

## 2. 本地环境与必跑检查

- 操作系统：Windows 10（1809+）/ Windows 11 x64
- SDK：.NET 10 SDK（版本见根目录 `global.json`，要求 `10.0.100` 及以上）

提 PR 前请依次运行以下三条命令，确保 **0 Warning / 0 Error** 且全部自检通过：

```powershell
# 1. Release 全量编译（所有 6 个项目）
dotnet build Shima.slnx -c Release --nologo

# 2. 核心逻辑、UI 冒烟与配置零污染自检
dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release --no-build -- --selftest

# 3. AirPods / BLE 解析与图标回归测试
dotnet run --project tools/AirPodsProbe/AirPodsProbe.csproj -c Release --no-build
```

---

## 3. 核心工程红线（请务必遵守）

1. **纯本地、零遥测、不碰隐私**：
   - 不上传任何用户数据或设备标识；新增任何需要联网的能力都必须默认关闭并在设置页提供显式开关。
   - AGY 模块只允许以**只读方式**（`SQLITE_OPEN_READONLY` + `PRAGMA query_only=ON`）读取本地 Antigravity SQLite 数据库，绝不写入、不锁库，绝不展示或落盘账号邮箱、凭据与对话正文。
2. **静止 0% CPU**：
   - 动效统一优先复用 `Core/SpringValue.cs` 弹簧物理与 `CompositionTarget.Rendering`。
   - 任何动画或轮询在静止时必须自动退订渲染循环并释放临时位图，绝不空转刷帧。
3. **视觉一致性与双语同步**：
   - 岛体同时支持深色与自适应浅色表面（`SurfaceThemeMode`），新增岛体 UI 需同时兼顾深/浅双主题对比度。
   - 设置窗口与托盘菜单保持常驻暖米黄宣纸风格（`#F6F4EC` / `#FAF9F5` / `#EFECE2` / `#141413`）。
   - 所有面向用户的可见文案必须写入 `src/Shima.App/Core/Loc.cs`，并同步补齐中、英两套。
4. **测试配置零污染**：
   - 所有新增自动化测试必须遵守 `AppConfig` 防写护栏（使用 `IsReadOnly = true` 或 `PersistencePathOverride` 指向临时目录），严禁改动用户真实的 `%APPDATA%\Shima\config.json`。
5. **零额外重依赖**：
   - 项目保持轻量与自包含单文件打包特性，非必要不引入新的 NuGet 包（本机 SQLite 已通过 Windows 内置 `winsqlite3.dll` P/Invoke 只读访问）。

---

## 4. 代码目录速查

| 路径 | 职责 |
|---|---|
| `src/Shima.App/Core/AgyUsageReader.cs` | 零依赖只读解析本地 Antigravity `conversations/*.db`（SQLite + Protobuf wire 解码、活跃会话快速探测） |
| `src/Shima.App/Core/AgyQuotaModels.cs` | AGY 配额、模型用量与活跃任务数据模型 |
| `src/Shima.App/Providers/AgyQuotaProvider.cs` | AGY 本地用量与外部配额快照的状态聚合与推送 |
| `src/Shima.App/IslandWindow.AgyQuota.cs` | 岛体收起态 / 展开态 AGY 卡片与右侧运行指示 UI |
| `src/Shima.App/IslandWindow.xaml(.cs)` | 主岛窗口、弹簧动画引擎与内容快照交叉淡化 |
| `src/Shima.App/Core/SpringValue.cs` | 核心弹簧物理求解器 |
| `src/Shima.App/Core/Loc.cs` | 全应用中英文双语词条 |
| `src/Shima.App/Settings/SettingsWindow.xaml(.cs)` | 设置中心窗口 |
| `tools/WeatherProbe/` | 全量离线自检与离屏 2× DPI 截图测试套件（含 `AgyQuotaTests.cs`、`V12FeaturesTests.cs`） |

---

## 5. 许可协议

向本仓库提交的代码贡献将与项目一致，按 [MIT License](LICENSE) 开源发布。
