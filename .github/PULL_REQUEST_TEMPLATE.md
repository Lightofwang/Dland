## 改动说明

<!-- 简述本 PR 解决的问题或新增的功能；如关联 Issue 请写 Closes #编号 -->

- 

## 本地验证

<!-- 请在提交前确认以下检查已在本地通过 -->

- [ ] `dotnet build Shima.slnx -c Release --nologo`（0 Warning / 0 Error）
- [ ] `dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release --no-build -- --selftest`（全部通过且真实 `config.json` 零污染）
- [ ] `dotnet run --project tools/AirPodsProbe/AirPodsProbe.csproj -c Release --no-build`（全部通过）

## 质量与规范自查

- [ ] 不修改 `<Version>`、`site/update.json` 及发版标签（由维护者统一发版）
- [ ] 纯本地只读，无多余联网、无明文邮箱/凭据/隐私泄露
- [ ] 动画静止自动停帧，保持空闲 0% CPU
- [ ] 若有可见文案改动，已同步补齐 `Loc.cs` 中英双语
- [ ] 若有 UI 改动，已适配深/浅双主题（请在下方附效果截图）

## 效果截图（UI 改动时填写）

<!-- 贴入深色 / 浅色或交互状态截图 -->
