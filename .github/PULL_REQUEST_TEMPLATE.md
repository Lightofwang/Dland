## 改动说明

<!-- 简述本 PR 解决的问题或新增的功能；如关联 Issue 请写 Closes #编号 -->

- 

## 本地验证

<!-- 请在提交前确认以下检查全部通过（0 Error / 0 Warning） -->

- [ ] `cargo fmt --all -- --check`
- [ ] `cargo clippy --workspace --all-targets -- -D warnings`
- [ ] `cargo test --workspace`
- [ ] `cargo run --bin DLAND -- --version` 与 `cargo run --bin DLAND -- --selftest`
- [ ] `cargo clippy --workspace --target x86_64-pc-windows-msvc -- -D warnings`（Windows 下另行确认 `cargo build --release --bin DLAND`）

## 质量与规范自查

- [ ] 里程碑变更已通过 `milestone-qa-auditor` 审计（`0 P0 / 0 P1`）
- [ ] 未重新引入已移除模块（AirPods、间奏玫瑰彩窗、SEP 插件系统）
- [ ] 未引入 Skia / Electron / OpenSSL / UPX 等重依赖或压缩壳
- [ ] 动画静止自动退回 `GetMessageW`，保持空闲 0% CPU
- [ ] 纯本地隐私安全，无明文邮箱/凭据落盘，损坏配置不覆写原文件
- [ ] 若有可见文案或 UI 改动，已同步中英双语并适配深/浅双主题
