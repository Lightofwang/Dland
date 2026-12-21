# 发布 Shima

推送版本标签会构建 GitHub Release 草稿。已公开的附件和已签名的草稿均不会被工作流覆盖。网站日常更新和应用正式发版分开执行。

1. 在本地完成 Release、Debug、ARM64 构建与 WeatherProbe、AirPodsProbe。确认标签与项目版本相同，检查 CI 结果和更新日志。发布工作流会基于同一个免安装单文件 `dist/Shima.exe` 一并构建双语当前用户安装包 `Shima-Setup.exe` 与 Brotli 压缩更新包 `Shima.exe.br`，在干净 Runner 中运行 `tools/test-installer.ps1` 与 `node tools/check-distribution.mjs dist`，并为三份二进制均生成 Sigstore 构建来源证明。
2. **零大文件下载离线签名（推荐，本机仅耗约 6 KB 流量）**：仅从草稿拉取 `update.json` 与 `SHA256SUMS.txt`（无需下载 `Shima.exe` / `Shima.exe.br` / `Shima-Setup.exe`），对照 GitHub Releases API 返回的服务端三件产物大小与 `sha256` 摘要无误后，使用维护者的离线私钥为 `update.json` 原始字节生成 `update.json.sig` 并上传至草稿，再将两份清单按原字节同步到 `site/` 目录并推上 `main`。不要在编辑器里重排 JSON 或转换换行。

~~~powershell
gh release download vX.Y.Z -D ./out/draft-meta -p update.json -p SHA256SUMS.txt
node tools/sign-update.mjs --sign --in ./out/draft-meta/update.json --out ./out/draft-meta/update.json.sig --key <private.pem>
gh release upload vX.Y.Z ./out/draft-meta/update.json.sig --clobber
~~~

3. **双通道校验（本机零下载 + 云端完整真字节复核）**：
   - 本机执行 `--remote` 模式核对 Ed25519 签名、`site/` 副本与 GitHub 服务端 `Shima.exe` / `Shima.exe.br` / `Shima-Setup.exe` 三件摘要：

~~~powershell
node tools/verify-release.mjs vX.Y.Z --remote
~~~

   - 触发纯云端独立校验工作流 `.github/workflows/verify-release.yml`，由 GitHub Runner 在云端机房完整下载全部附件、流式重算三件产物 SHA-256 与 Brotli 还原哈希、核对 `site/` 副本并校验三件产物的 Sigstore 构建来源证明（0 字节本机流量）：

~~~powershell
gh workflow run verify-release.yml -f tag=vX.Y.Z -f check_site=true
~~~

   - 如需在本地离线环境亲自下载全部附件复算二进制哈希与 Brotli 往返还原，仍支持完整本地模式：

~~~powershell
node tools/verify-release.mjs vX.Y.Z ./out/verified-draft
~~~

   任一条件不符时保持草稿，修正后重新核验。
4. 确认云端校验全绿且草稿未再变化，公开该版本（`gh release edit vX.Y.Z --draft=false`）。紧接着执行 `tools/deploy-site.ps1` 部署配对清单，等待远端读取校验（含 `update.json`、`.sig` 与 `/download/vX.Y.Z/{Shima.exe,Shima-Setup.exe,Shima.exe.br}` `HEAD` 及 16 字节 Range 头校验）成功。旧站点在配对文件上线前仍指向旧版。
5. 正式构建需要调整时用新版本号。不要改写已发布版本的文件。

本地部署使用 `tools/pack.ps1 -Deploy -DeployPath` 指定目标路径（本地现编，不消耗外网流量）。若托盘应用没有可关闭的主窗口，先从托盘正常退出，避免覆盖仍在使用的程序。
