using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

internal static class UpdateServiceTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri is not null) RequestedUris.Add(request.RequestUri);
            return Task.FromResult(responder(request));
        }
    }

    public static bool Run()
    {
        Console.WriteLine("=== UpdateService / Quota 双目录与 100% 满额池离线自检 ===");

        var passed = 0;
        var failed = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                if (ok)
                {
                    passed++;
                    Console.WriteLine($"  ✓ {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  ✗ {name} —— {detail}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  ✗ {name} —— {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 0. 多架构：清单按 RID 选产物、PE Machine 校验，绝不跨架构覆盖
        RunCase("多架构: x64 读顶层 / ARM64 只读 artifacts / 缺 ARM64 产物不给下载 / PE Machine 校验", () =>
        {
            var x64Hash = new string('a', 64);
            var armHash = new string('b', 64);
            var manifest = $$"""
            {
              "version": "2.0.0",
              "exeSha256": "{{x64Hash}}",
              "exeSize": 100,
              "urls": ["https://github.com/Miruku-H/Shima/releases/download/v2.0.0/Shima.exe"],
              "artifacts": {
                "win-arm64": {
                  "exeSha256": "{{armHash}}",
                  "exeSize": 200,
                  "urls": ["https://github.com/Miruku-H/Shima/releases/download/v2.0.0/Shima-arm64.exe"]
                }
              }
            }
            """;

            var x64 = UpdateService.ParseManifestJson(manifest, UpdateService.RidX64);
            if (x64 is null || x64.ExeSha256 != x64Hash || x64.Urls.Count != 1 || !x64.Urls[0].EndsWith("/Shima.exe", StringComparison.Ordinal))
                return (false, "x64 must read top-level fields");

            var arm = UpdateService.ParseManifestJson(manifest, UpdateService.RidArm64);
            if (arm is null || arm.ExeSha256 != armHash || arm.ExeSize != 200 || arm.Urls.Count != 1 || !arm.Urls[0].EndsWith("/Shima-arm64.exe", StringComparison.Ordinal))
                return (false, "arm64 must read artifacts[win-arm64]");

            // 老清单（只有顶层 x64 字段）：ARM64 客户端拿不到任何下载地址，只能走手动下载
            var legacy = $$"""
            { "version": "2.0.0", "exeSha256": "{{x64Hash}}", "exeSize": 100,
              "urls": ["https://github.com/Miruku-H/Shima/releases/download/v2.0.0/Shima.exe"] }
            """;
            var armLegacy = UpdateService.ParseManifestJson(legacy, UpdateService.RidArm64);
            if (armLegacy is null) return (false, "legacy manifest must still parse on arm64 (version info)");
            if (armLegacy.Urls.Count != 0 || armLegacy.ExeSha256 is not null || armLegacy.CanDirectInstall)
                return (false, "arm64 must never be handed the x64 artifact");

            // GitHub Release 回落与 SHA256SUMS：按架构认文件名
            var gh = """
            { "tag_name": "v2.0.0", "assets": [
              { "name": "Shima.exe", "size": 100, "browser_download_url": "https://github.com/Miruku-H/Shima/releases/download/v2.0.0/Shima.exe" },
              { "name": "Shima-arm64.exe", "size": 200, "browser_download_url": "https://github.com/Miruku-H/Shima/releases/download/v2.0.0/Shima-arm64.exe" } ] }
            """;
            var ghArm = UpdateService.ParseGithubReleaseJson(gh, UpdateService.RidArm64, out _);
            var ghX64 = UpdateService.ParseGithubReleaseJson(gh, UpdateService.RidX64, out _);
            if (ghArm is null || ghArm.Urls.Count != 1 || !ghArm.Urls[0].EndsWith("/Shima-arm64.exe", StringComparison.Ordinal))
                return (false, "github fallback arm64 asset selection failed");
            if (ghX64 is null || ghX64.Urls.Count != 1 || !ghX64.Urls[0].EndsWith("/Shima.exe", StringComparison.Ordinal))
                return (false, "github fallback x64 asset selection failed");

            var sums = $"{x64Hash}  Shima.exe\n{armHash} *Shima-arm64.exe\n";
            if (UpdateService.ParseSha256Sums(sums, UpdateService.RidArm64).ExeSha256 != armHash
                || UpdateService.ParseSha256Sums(sums, UpdateService.RidX64).ExeSha256 != x64Hash)
                return (false, "SHA256SUMS per-arch lookup failed");

            // PE Machine：构造最小 PE 头
            static byte[] FakePe(ushort machine)
            {
                var b = new byte[0x100];
                b[0] = (byte)'M'; b[1] = (byte)'Z';
                BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
                b[0x80] = (byte)'P'; b[0x81] = (byte)'E';
                BitConverter.GetBytes(machine).CopyTo(b, 0x84);
                return b;
            }

            var dir = Path.Combine(Path.GetTempPath(), "shima-pe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var x64Exe = Path.Combine(dir, "x64.exe");
                var armExe = Path.Combine(dir, "arm.exe");
                var mzOnly = Path.Combine(dir, "mz.exe");
                File.WriteAllBytes(x64Exe, FakePe(UpdateService.PeMachineAmd64));
                File.WriteAllBytes(armExe, FakePe(UpdateService.PeMachineArm64));
                File.WriteAllBytes(mzOnly, [(byte)'M', (byte)'Z', 0, 0]);

                if (!UpdateService.IsExecutableForRid(x64Exe, UpdateService.RidX64)) return (false, "x64 exe rejected on x64");
                if (!UpdateService.IsExecutableForRid(armExe, UpdateService.RidArm64)) return (false, "arm64 exe rejected on arm64");
                if (UpdateService.IsExecutableForRid(x64Exe, UpdateService.RidArm64)) return (false, "x64 exe accepted on arm64");
                if (UpdateService.IsExecutableForRid(armExe, UpdateService.RidX64)) return (false, "arm64 exe accepted on x64");
                if (UpdateService.IsExecutableForRid(mzOnly, UpdateService.RidX64)) return (false, "bare MZ must be rejected");

                // 真产物：测试进程自身的 exe 必须通过本机架构校验
                var self = Environment.ProcessPath;
                if (self is not null && !UpdateService.IsExecutableForRid(self, UpdateService.CurrentArtifactRid))
                    return (false, "own process exe failed native PE machine check");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }

            return (true, "");
        });

        // 1. SemVer 解析与比较
        RunCase("SemVer: 标准版本、v 前缀、预发布优先级、build 元数据与非法格式拦截", () =>
        {
            if (!UpdateService.IsNewerVersion("1.1.0", "1.0.2")) return (false, "1.1.0 > 1.0.2 failed");
            if (!UpdateService.IsNewerVersion("v2.0.0", "1.9.9")) return (false, "v2.0.0 > 1.9.9 failed");
            if (UpdateService.IsNewerVersion("1.0.2", "1.0.2")) return (false, "same version marked newer");
            if (UpdateService.IsNewerVersion("1.0.1", "1.0.2")) return (false, "older version marked newer");
            if (UpdateService.CompareVersions("v1.1.0+abc", "1.1.0+def") != 0) return (false, "build metadata not ignored");
            if (UpdateService.CompareVersions("1.1.0", "1.1.0-beta.1") <= 0) return (false, "stable must beat prerelease");
            if (UpdateService.CompareVersions("1.1.0-alpha.2", "1.1.0-alpha.10") >= 0) return (false, "numeric prerelease ordering failed");
            if (UpdateService.CompareVersions("1.1.0-1", "1.1.0-alpha") >= 0) return (false, "numeric prerelease must sort before alpha");

            string?[] bad = [null, "", "abc", "1", "1.2.3-", "1.2.3-a..b", "1.2.3-bad/char"];
            foreach (var b in bad)
            {
                if (UpdateService.TryParseSemVer(b, out _))
                    return (false, $"accepted invalid semver '{b}'");
            }

            return (true, "ok");
        });

        // 2. URL 主机白名单校验
        RunCase("URL Allowlist: 仅允许四个受信任 HTTPS 主机，拒绝 HTTP/伪造子域/凭据/非默认端口/非白名单", () =>
        {
            string[] good =
            [
                "https://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe.br",
                "https://objects.githubusercontent.com/github-production-release-asset-123/Shima.exe",
                "https://release-assets.githubusercontent.com/asset/Shima.exe.br",
                "https://shima.miruku.tech/update.json",
            ];
            foreach (var u in good)
            {
                if (!UpdateService.IsTrustedDownloadUrl(u))
                    return (false, $"rejected valid url: {u}");
            }

            string?[] bad =
            [
                null,
                "",
                "http://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe",
                "https://evil.com/Shima.exe",
                "https://github.com.evil.com/Shima.exe",
                "https://evil-github.com/Shima.exe",
                "https://user:pass@github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe",
                "https://github.com:8443/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe",
                "file:///C:/Windows/System32/cmd.exe",
            ];
            foreach (var u in bad)
            {
                if (UpdateService.IsTrustedDownloadUrl(u))
                    return (false, $"accepted untrusted url: {u}");
            }

            return (true, "ok");
        });

        // 3. update.json 与 GitHub Releases JSON 解析
        RunCase("Manifest & GitHub Releases JSON 解析：过滤非信任 URL、优先 .br、支持 SHA256SUMS 与拒绝草稿/预发布", () =>
        {
            var exeHash = new string('a', 64);
            var brHash = new string('B', 64);
            var manifestJson = $$"""
            {
              "version": "1.1.0",
              "tag": "v1.1.0",
              "publishedAt": "2026-12-06T10:00:00Z",
              "releaseUrl": "https://evil.example/fake",
              "notesZh": "中文更新说明",
              "notesEn": "English release notes",
              "exeSha256": "{{exeHash}}",
              "exeSize": 190000000,
              "brSha256": "{{brHash}}",
              "brSize": 61000000,
              "urls": [
                "https://evil.com/Shima.exe.br",
                "https://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe",
                "https://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe.br"
              ]
            }
            """;

            var parsed = UpdateService.ParseManifestJson(manifestJson);
            if (parsed is null) return (false, "ParseManifestJson returned null");
            if (parsed.Version != "1.1.0" || parsed.Tag != "v1.1.0") return (false, $"ver/tag={parsed.Version}/{parsed.Tag}");
            if (parsed.ExeSha256 != exeHash || parsed.BrSha256 != brHash.ToLowerInvariant()) return (false, "hash normalization failed");
            if (!parsed.ReleaseUrl.StartsWith("https://github.com/Miruku-H/Shima/releases/tag/", StringComparison.Ordinal))
                return (false, $"untrusted releaseUrl was not sanitized: {parsed.ReleaseUrl}");
            if (parsed.Urls.Count != 2 || !parsed.Urls[0].EndsWith(".br", StringComparison.OrdinalIgnoreCase))
                return (false, $"urls ordering/filtering failed: {string.Join(", ", parsed.Urls)}");
            if (parsed.GetLocalizedNotes(isZh: true) != "中文更新说明" || parsed.GetLocalizedNotes(isZh: false) != "English release notes")
                return (false, "localized notes failed");

            var ghJson = $$"""
            {
              "tag_name": "v1.2.0",
              "draft": false,
              "prerelease": false,
              "published_at": "2026-12-07T08:00:00Z",
              "html_url": "https://github.com/Miruku-H/Shima/releases/tag/v1.2.0",
              "body": "Release body",
              "assets": [
                {
                  "name": "Shima.exe",
                  "size": 192000000,
                  "browser_download_url": "https://github.com/Miruku-H/Shima/releases/download/v1.2.0/Shima.exe"
                },
                {
                  "name": "Shima.exe.br",
                  "size": 60000000,
                  "browser_download_url": "https://github.com/Miruku-H/Shima/releases/download/v1.2.0/Shima.exe.br",
                  "digest": "sha256:{{brHash}}"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 160,
                  "browser_download_url": "https://github.com/Miruku-H/Shima/releases/download/v1.2.0/SHA256SUMS.txt"
                }
              ]
            }
            """;

            var ghParsed = UpdateService.ParseGithubReleaseJson(ghJson, out var sumsUrl);
            if (ghParsed is null) return (false, "ParseGithubReleaseJson returned null");
            if (ghParsed.Version != "1.2.0" || ghParsed.BrSha256 != brHash.ToLowerInvariant()) return (false, "gh fields wrong");
            if (sumsUrl is null || !sumsUrl.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)) return (false, "missing SHA256SUMS asset url");

            var (sumExe, sumBr) = UpdateService.ParseSha256Sums($"{exeHash}  Shima.exe\n{brHash}  Shima.exe.br\n");
            if (sumExe != exeHash || sumBr != brHash.ToLowerInvariant())
                return (false, $"ParseSha256Sums failed: exe={sumExe}, br={sumBr}");

            var draftJson = """{"tag_name":"v9.0.0","draft":true,"prerelease":false,"assets":[]}""";
            var preJson = """{"tag_name":"v9.0.0-rc.1","draft":false,"prerelease":true,"assets":[]}""";
            if (UpdateService.ParseGithubReleaseJson(draftJson, out _) is not null
                || UpdateService.ParseGithubReleaseJson(preJson, out _) is not null)
            {
                return (false, "draft or prerelease was not rejected");
            }

            return (true, "ok");
        });

        // 4. Brotli 往返解压 + SHA-256 通过与篡改拦截
        RunCase("Brotli + SHA-256: 正常压缩包校验解压一致，篡改 .br / 解压后哈希不符 / 缺失哈希均拦截", () =>
        {
            var dir = CreateTempDir("shima-upd-br");
            try
            {
                var payload = BuildSyntheticPePayload(seed: 42, size: 128 * 1024);
                var exeSha = ComputeSha256Hex(payload);
                var brBytes = CompressBrotli(payload);
                var brSha = ComputeSha256Hex(brBytes);

                var brPath = Path.Combine(dir, "Shima.exe.br");
                var outExePath = Path.Combine(dir, "Shima.exe");
                File.WriteAllBytes(brPath, brBytes);

                var (ok, errCode, errDetail) = UpdateService.VerifyAndDecompressBrotliToExe(brPath, brSha, exeSha, outExePath);
                if (!ok) return (false, $"valid brotli failed: {errCode} {errDetail}");
                if (!File.ReadAllBytes(outExePath).AsSpan().SequenceEqual(payload))
                    return (false, "decompressed bytes differ from original");

                // 篡改期望的 exe 哈希 -> 必须拒绝
                var wrongExeSha = new string('0', 64);
                var outExe2 = Path.Combine(dir, "Shima-bad-exe.exe");
                var (ok2, err2, _) = UpdateService.VerifyAndDecompressBrotliToExe(brPath, brSha, wrongExeSha, outExe2);
                if (ok2 || err2 != "hash_mismatch") return (false, $"expected hash_mismatch on exe tamper, got ok={ok2} err={err2}");

                // 篡改 .br 字节 -> 必须拒绝
                var tamperedBr = (byte[])brBytes.Clone();
                tamperedBr[^1] ^= 0xFF;
                var tamperedPath = Path.Combine(dir, "tampered.br");
                File.WriteAllBytes(tamperedPath, tamperedBr);
                var (ok3, err3, _) = UpdateService.VerifyAndDecompressBrotliToExe(tamperedPath, brSha, exeSha, Path.Combine(dir, "out3.exe"));
                if (ok3 || err3 != "hash_mismatch") return (false, $"expected hash_mismatch on br tamper, got ok={ok3} err={err3}");

                // 缺失哈希 -> 必须拒绝
                var (ok4, err4, _) = UpdateService.VerifyAndDecompressBrotliToExe(brPath, "", exeSha, Path.Combine(dir, "out4.exe"));
                if (ok4 || err4 != "hash_missing") return (false, $"expected hash_missing, got ok={ok4} err={err4}");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 5. 端到端离线检查 + 签名静态清单回落 + 下载校验 + 重定向防逃逸 + 节流与跳过 + 预览只读
        RunCase("UpdateService 端到端离线流：主清单失败回落已签名静态镜像、流式下载校验、拦截恶意重定向与 6h 节流", () =>
        {
            var dir = CreateTempDir("shima-upd-e2e");
            try
            {
                var targetDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "stage");
                Directory.CreateDirectory(targetDir);
                var targetExe = Path.Combine(targetDir, "Shima.exe");
                File.WriteAllBytes(targetExe, BuildSyntheticPePayload(seed: 1, size: 4096));

                var newPayload = BuildSyntheticPePayload(seed: 99, size: 64 * 1024);
                var newExeSha = ComputeSha256Hex(newPayload);
                var newBrBytes = CompressBrotli(newPayload);
                var newBrSha = ComputeSha256Hex(newBrBytes);

                var (testPubKey, signWithTestKey) = CreateDeterministicEd25519TestSigner();
                UpdateService.ManifestPublicKeyOverrideForTest = testPubKey;

                var lastVerCfg = new AppConfig { AutoCheckUpdates = true, LastLaunchedVersion = "1.0.2" };
                var testPath = Path.Combine(dir, "cfg-fallback.json");
                lastVerCfg.SaveToFile(testPath);
                var reloadedCfg = AppConfig.LoadFromFile(testPath);
                if (reloadedCfg.LastLaunchedVersion != "1.0.2")
                    return (false, $"LastLaunchedVersion roundtrip failed: {reloadedCfg.LastLaunchedVersion}");

                // 测试主源返回 HTML（SPA 回退）且 GitHub Release 镜像 404 时，已签名的 raw 静态清单回落链路正常命中（且不请求未签名 GitHub API）
                var fallbackManifestJson = $$"""
                {
                  "version": "1.1.1",
                  "tag": "v1.1.1",
                  "publishedAt": "2026-12-06T05:30:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v1.1.1",
                  "notesZh": "v1.1.1 免限流清单测试",
                  "notesEn": "v1.1.1 rate-limit-free manifest test",
                  "exeSha256": "{{newExeSha}}",
                  "exeSize": {{newPayload.Length}},
                  "urls": ["https://github.com/Miruku-H/Shima/releases/download/v1.1.1/Shima.exe"]
                }
                """;
                var fallbackManifestBytes = Encoding.UTF8.GetBytes(fallbackManifestJson);
                var fallbackManifestSig = signWithTestKey(fallbackManifestBytes);

                using var fallbackHandler = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    if (u == UpdateService.PrimaryManifestUrl || u == UpdateService.PrimaryManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<!doctype html><html>SPA fallback</html>", Encoding.UTF8, "text/html") };
                    if (u == UpdateService.FallbackReleaseManifestUrl || u == UpdateService.FallbackReleaseManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (u == UpdateService.FallbackRawManifestUrl)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fallbackManifestBytes) };
                    if (u == UpdateService.FallbackRawManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fallbackManifestSig) };
                    if (u == UpdateService.FallbackGithubReleaseUrl)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });
                var fbCfgPath = Path.Combine(dir, "cfg-raw-fallback.json");
                var fbCfg = new AppConfig { PersistencePathOverride = fbCfgPath };
                using var fallbackSvc = new UpdateService(
                    fbCfg,
                    () => { },
                    currentVersionOverride: "1.0.2",
                    clockUtc: () => DateTimeOffset.UtcNow,
                    customHandler: fallbackHandler,
                    targetExeOverride: null,
                    stagingRootOverride: null,
                    launchHelperOverride: null);
                var fbSnap = fallbackSvc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                fbCfg.Flush();
                if (fbSnap.Status != UpdateStatus.Available || fbSnap.AvailableUpdate?.Version != "1.1.1")
                    return (false, $"expected signed raw fallback v1.1.1, got status={fbSnap.Status} ver={fbSnap.AvailableUpdate?.Version} err={fbSnap.ErrorCode}:{fbSnap.ErrorDetail}");
                if (fallbackHandler.RequestedUris.Exists(u => u.AbsoluteUri == UpdateService.FallbackGithubReleaseUrl))
                    return (false, "unsigned GitHub Releases API fallback must not be queried");
                if (!File.Exists(fbCfgPath) || AppConfig.LoadFromFile(fbCfgPath).LastUpdateCheckUtc is null)
                    return (false, "fallbackSvc did not persist LastUpdateCheckUtc to isolated config");

                var releaseManifestJson = $$"""
                {
                  "version": "1.1.0",
                  "tag": "v1.1.0",
                  "publishedAt": "2026-12-06T06:00:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v1.1.0",
                  "notesZh": "Update 1.1.0",
                  "notesEn": "Update 1.1.0",
                  "exeSha256": "{{newExeSha}}",
                  "exeSize": {{newPayload.Length}},
                  "brSha256": "{{newBrSha}}",
                  "brSize": {{newBrBytes.Length}},
                  "urls": [
                    "https://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe.br",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe"
                  ]
                }
                """;
                var releaseManifestBytes = Encoding.UTF8.GetBytes(releaseManifestJson);
                var releaseManifestSig = signWithTestKey(releaseManifestBytes);

                var mode = "normal";
                using var handler = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    if (u == UpdateService.PrimaryManifestUrl
                        || u == UpdateService.PrimaryManifestUrl + ".sig"
                        || u == UpdateService.FallbackRawManifestUrl
                        || u == UpdateService.FallbackRawManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (u == UpdateService.FallbackReleaseManifestUrl)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(releaseManifestBytes) };
                    if (u == UpdateService.FallbackReleaseManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(releaseManifestSig) };
                    if (u.EndsWith("Shima.exe.br", StringComparison.Ordinal))
                    {
                        if (mode == "bad-redirect")
                        {
                            var redir = new HttpResponseMessage(HttpStatusCode.Found);
                            redir.Headers.Location = new Uri("https://evil.example/Shima.exe.br");
                            return redir;
                        }
                        if (mode == "tamper")
                        {
                            var bad = (byte[])newBrBytes.Clone();
                            bad[0] ^= 0xAA;
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bad) };
                        }
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newBrBytes) };
                    }
                    if (u.EndsWith("Shima.exe", StringComparison.Ordinal))
                    {
                        if (mode == "bad-redirect")
                        {
                            var redir = new HttpResponseMessage(HttpStatusCode.Found);
                            redir.Headers.Location = new Uri("https://evil.example/Shima.exe");
                            return redir;
                        }
                        if (mode == "tamper")
                        {
                            var bad = (byte[])newPayload.Clone();
                            bad[^1] ^= 0x55;
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bad) };
                        }
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newPayload) };
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                var nowUtc = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
                var e2eCfgPath = Path.Combine(dir, "cfg-e2e.json");
                var cfg = new AppConfig { PersistencePathOverride = e2eCfgPath };
                var shutdownCalled = false;
                string? launchedPath = null;
                string[]? launchedArgs = null;

                using var svc = new UpdateService(
                    config: cfg,
                    requestShutdown: () => shutdownCalled = true,
                    currentVersionOverride: "1.0.2",
                    clockUtc: () => nowUtc,
                    customHandler: handler,
                    targetExeOverride: targetExe,
                    stagingRootOverride: stageDir,
                    launchHelperOverride: (p, a) => { launchedPath = p; launchedArgs = a; return true; },
                    isAutoStartLaunch: true);

                try
                {
                    // 1) 主清单 503 -> 回落已签名的 Release 静态清单
                    var snap = svc.CheckForUpdatesAsync(force: false).GetAwaiter().GetResult();
                    if (snap.Status != UpdateStatus.Available || !snap.HasUpdate || snap.AvailableUpdate?.Version != "1.1.0")
                        return (false, $"fallback check failed: status={snap.Status} ver={snap.AvailableUpdate?.Version} err={snap.ErrorCode}");
                    if (snap.AvailableUpdate.ExeSha256 != newExeSha || snap.AvailableUpdate.BrSha256 != newBrSha)
                        return (false, "manifest hashes mismatch");

                    // 2) 6 小时节流（force:false 不应发新请求）
                    var reqCountBefore = handler.RequestedUris.Count;
                    nowUtc = nowUtc.AddHours(2);
                    _ = svc.CheckForUpdatesAsync(force: false).GetAwaiter().GetResult();
                    if (handler.RequestedUris.Count != reqCountBefore)
                        return (false, "6h throttle did not suppress second auto check");

                    // 3) 跳过此版本与清除跳过（且只落盘到隔离临时路径）
                    svc.SkipCurrentUpdate();
                    if (svc.CurrentSnapshot.HasUpdate || !svc.CurrentSnapshot.IsSkipped || cfg.SkippedVersion != "1.1.0")
                        return (false, "SkipCurrentUpdate state wrong");
                    if (!File.Exists(e2eCfgPath) || AppConfig.LoadFromFile(e2eCfgPath).SkippedVersion != "1.1.0")
                        return (false, "SkipCurrentUpdate did not persist to isolated config");
                    svc.ClearSkippedVersion();
                    if (!svc.CurrentSnapshot.HasUpdate || svc.CurrentSnapshot.IsSkipped)
                        return (false, "ClearSkippedVersion failed");
                    if (AppConfig.LoadFromFile(e2eCfgPath).SkippedVersion is not null)
                        return (false, "ClearSkippedVersion did not clear isolated config");

                    // 4) 重定向至非白名单域名 -> 拦截且不残留临时文件
                    mode = "bad-redirect";
                    var redirSnap = svc.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                    if (redirSnap.Status != UpdateStatus.Error || redirSnap.ErrorCode != "untrusted_url")
                        return (false, $"expected untrusted_url, got {redirSnap.Status}/{redirSnap.ErrorCode}");
                    if (Directory.Exists(stageDir) && Directory.GetFiles(stageDir).Length != 0)
                        return (false, "leftover temp files after redirect block");

                    // 5) 篡改响应 -> 校验失败并清理临时文件
                    mode = "tamper";
                    var tamperSnap = svc.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                    if (tamperSnap.Status != UpdateStatus.Error || tamperSnap.ErrorCode != "hash_mismatch")
                        return (false, $"expected hash_mismatch, got {tamperSnap.Status}/{tamperSnap.ErrorCode}");
                    if (Directory.GetFiles(stageDir).Length != 0)
                        return (false, "leftover temp files after hash mismatch");

                    // 6) 正常下载 .br -> 校验解压 -> 启动自替换进程并请求退出
                    mode = "normal";
                    var okSnap = svc.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                    if (okSnap.Status != UpdateStatus.Applying || !shutdownCalled || launchedPath is null || launchedArgs is null)
                        return (false, $"apply launch failed: status={okSnap.Status} shutdown={shutdownCalled}");
                    if (!File.Exists(launchedPath) || UpdateService.ComputeFileSha256(launchedPath) != newExeSha)
                        return (false, "staged exe missing or hash mismatch");
                    if (!Array.Exists(launchedArgs, a => a == "--apply-update")
                        || !Array.Exists(launchedArgs, a => a == "--autostart")
                        || !Array.Exists(launchedArgs, a => a == newExeSha))
                    {
                        return (false, $"unexpected helper args: {string.Join(' ', launchedArgs)}");
                    }

                    // 7) 预览更新不可覆盖真实 exe
                    var preview = UpdateService.CreatePreviewUpdateInfo("9.9.9", "1.0.2");
                    if (!preview.IsPreview || preview.CanDirectInstall || preview.Version != "9.9.9")
                        return (false, "preview UpdateInfo invalid");

                    return (true, "ok");
                }
                finally
                {
                    cfg.Flush();
                }
            }
            finally
            {
                UpdateService.ManifestPublicKeyOverrideForTest = null;
                TryDeleteDir(dir);
            }
        });

        // 6. 备份轮转（最多 3 份）、校验失败自动回滚与 --cleanup-update 目录隔离
        RunCase("ApplyUpdateCore: 最多保留 3 份备份、二次校验失败自动回滚、--cleanup-update 严守 ShimaUpdate 临时目录", () =>
        {
            var dir = CreateTempDir("shima-upd-apply");
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "ShimaUpdate");
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(stageDir);

                var targetExe = Path.Combine(appDir, "Shima.exe");
                var oldBytes = BuildSyntheticPePayload(seed: 10, size: 8192);
                var newBytes = BuildSyntheticPePayload(seed: 20, size: 12288);
                var newHash = ComputeSha256Hex(newBytes);
                File.WriteAllBytes(targetExe, oldBytes);

                // 预先放置 4 份历史备份
                string[] presetBackups =
                [
                    "Shima.exe.backup-20261201-080000",
                    "Shima.exe.backup-20261202-080000",
                    "Shima.exe.backup-20261203-080000",
                    "Shima.exe.backup-20261204-080000",
                ];
                foreach (var b in presetBackups)
                    File.WriteAllBytes(Path.Combine(appDir, b), oldBytes);

                var stagedExe = Path.Combine(stageDir, "Shima-1.1.0.exe");
                File.WriteAllBytes(stagedExe, newBytes);
                var markerPath = Path.Combine(dir, "state", "update-failure.json");

                // (a) 模拟替换后校验失败 -> 必须回滚到 oldBytes、落盘故障标记并重拉旧版 exe
                var rbRelaunchCount = 0;
                var rbTargetWasOldAtLaunch = false;
                var rbMarkerExistedAtLaunch = false;
                var (rbOk, _, rbErr) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: false,
                    maxBackups: 3,
                    hashTargetOverrideForTest: _ => new string('f', 64),
                    launchCallbackOverride: (exe, args) =>
                    {
                        rbRelaunchCount++;
                        rbMarkerExistedAtLaunch = File.Exists(markerPath);
                        rbTargetWasOldAtLaunch = File.Exists(exe) && File.ReadAllBytes(exe).AsSpan().SequenceEqual(oldBytes);
                        return args.Length == 0;
                    },
                    failureMarkerPathOverride: markerPath);

                if (rbOk || rbErr != "target_hash_mismatch_rolled_back")
                    return (false, $"expected rollback error, got ok={rbOk} err={rbErr}");
                if (!File.ReadAllBytes(targetExe).AsSpan().SequenceEqual(oldBytes))
                    return (false, "target exe was not rolled back to original bytes");
                if (rbRelaunchCount != 1 || !rbTargetWasOldAtLaunch || !rbMarkerExistedAtLaunch)
                    return (false, $"expected 1 relaunch of rolled-back old exe after marker write: count={rbRelaunchCount}, wasOld={rbTargetWasOldAtLaunch}, marker={rbMarkerExistedAtLaunch}");

                // (b) 正常替换 -> 目标成为 newBytes、备份轮转至最多 3 份、保留 --autostart / --cleanup-update / --just-updated，并清理故障标记
                string[]? relaunchArgs = null;
                var (applyOk, _, applyErr) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: true,
                    maxBackups: 3,
                    hashTargetOverrideForTest: null,
                    launchCallbackOverride: (_, a) =>
                    {
                        relaunchArgs = a;
                        return UpdateService.ConfirmUpdateStartup(a);
                    },
                    fromVersion: "1.0.2",
                    failureMarkerPathOverride: markerPath);

                if (!applyOk) return (false, $"ApplyUpdateCore failed: {applyErr}");
                if (File.Exists(markerPath))
                    return (false, "successful ApplyUpdateCore did not clear stale failure marker");
                if (!File.ReadAllBytes(targetExe).AsSpan().SequenceEqual(newBytes))
                    return (false, "target exe does not match newBytes");

                var remainingBackups = Directory.GetFiles(appDir, "Shima.exe.backup-*");
                if (remainingBackups.Length != 3)
                    return (false, $"expected 3 backups after rotation, got {remainingBackups.Length}");
                if (File.Exists(Path.Combine(appDir, "Shima.exe.backup-20261201-080000")))
                    return (false, "oldest backup was not pruned");
                if (relaunchArgs is null
                    || !Array.Exists(relaunchArgs, a => a == "--cleanup-update")
                    || !Array.Exists(relaunchArgs, a => a == "--autostart")
                    || !UpdateService.TryGetJustUpdatedFromVersion(relaunchArgs, out var parsedFromVer)
                    || parsedFromVer != "1.0.2")
                {
                    return (false, "relaunch args missing --cleanup-update, --autostart, or --just-updated 1.0.2");
                }

                // (c) --cleanup-update 目录隔离
                var outsideFile = Path.Combine(dir, "do-not-delete.txt");
                File.WriteAllText(outsideFile, "keep");
                var traversal = Path.Combine(stageDir, "..", "do-not-delete.txt");
                if (UpdateService.IsPathInsideUpdateTempDir(outsideFile, stageDir)
                    || UpdateService.IsPathInsideUpdateTempDir(traversal, stageDir)
                    || UpdateService.TryCleanupStagedFile(outsideFile, stageDir)
                    || UpdateService.TryCleanupStagedFile(traversal, stageDir)
                    || !File.Exists(outsideFile))
                {
                    return (false, "cleanup failed to reject path outside temp staging dir");
                }

                if (!UpdateService.IsPathInsideUpdateTempDir(stagedExe, stageDir)
                    || !UpdateService.TryCleanupStagedFile(stagedExe, stageDir)
                    || File.Exists(stagedExe))
                {
                    return (false, "cleanup failed to delete valid staged file");
                }

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 7. AppConfig.AutoCheckUpdates 默认 true、持久化与 ResetSection
        RunCase("AppConfig: AutoCheckUpdates 默认 true、SkippedVersion 往返持久化与 General 重置恢复", () =>
        {
            var dir = CreateTempDir("shima-upd-cfg");
            try
            {
                var defCfg = new AppConfig();
                if (!defCfg.AutoCheckUpdates || defCfg.SkippedVersion is not null)
                    return (false, $"bad defaults: AutoCheckUpdates={defCfg.AutoCheckUpdates} Skipped={defCfg.SkippedVersion}");

                var path = Path.Combine(dir, "config.json");
                defCfg.AutoCheckUpdates = false;
                defCfg.SkippedVersion = "  1.1.0  ";
                defCfg.LastUpdateCheckUtc = new DateTimeOffset(2026, 12, 6, 8, 30, 0, TimeSpan.Zero);
                defCfg.SaveToFile(path);

                var loaded = AppConfig.LoadFromFile(path);
                if (loaded.AutoCheckUpdates || loaded.SkippedVersion != "1.1.0" || loaded.LastUpdateCheckUtc is null)
                    return (false, $"roundtrip failed: auto={loaded.AutoCheckUpdates} skip={loaded.SkippedVersion}");

                loaded.ResetSection(SettingsSection.General);
                if (!loaded.AutoCheckUpdates || loaded.SkippedVersion is not null)
                    return (false, $"ResetSection(General) failed: auto={loaded.AutoCheckUpdates} skip={loaded.SkippedVersion}");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 8. AgyQuotaParser 100% 满额池支持 resetTimeMs=null / <=0
        RunCase("AgyQuotaParser: 未消耗 100% 满额池允许 resetTimeMs=null/<=0（IsReset=false, Effective=1.0, Ok），低额缺 resetTimeMs 仍拒绝", () =>
        {
            const long NowMs = 1_795_760_000_000L;
            var json = $$"""
            [
              {
                "id": "acct1::gemini-5h",
                "resetTimeMs": null,
                "lastAt": {{NowMs - 10_000}},
                "remainingFraction": 1.0,
                "checkpoints": []
              },
              {
                "id": "acct1::3p-5h",
                "resetTimeMs": 0,
                "lastAt": {{NowMs - 10_000}},
                "fraction": 1.0
              },
              {
                "id": "acct1::argon-5h",
                "lastAt": {{NowMs - 10_000}},
                "remainingFraction": 0.9995
              },
              {
                "id": "acct1::gemini-weekly",
                "resetTimeMs": null,
                "lastAt": {{NowMs - 10_000}},
                "remainingFraction": 0.72
              }
            ]
            """;

            var snap = AgyQuotaParser.ParseQuotaSamples(json, timelineJson: null, NowMs);
            if (!snap.HasQuotaData || snap.Pools.Count != 3)
                return (false, $"expected 3 full pools, got HasData={snap.HasQuotaData} count={snap.Pools.Count}");

            AgyPoolGroup? gem = null, tp = null, argon = null;
            foreach (var p in snap.Pools)
            {
                if (p.Key == "gemini") gem = p;
                else if (p.Key == "3p") tp = p;
                else if (p.Key == "argon") argon = p;
            }

            if (gem?.Window5h is not { ResetTimeMs: null, IsReset: false, EffectiveFraction: 1.0, Tone: AgyQuotaTone.Ok })
                return (false, $"gemini-5h unexpected: {gem?.Window5h}");
            if (gem.WindowWeekly is not null)
                return (false, "depleted pool (0.72) with null resetTimeMs should have been rejected");
            if (tp?.Window5h is not { ResetTimeMs: null, IsReset: false, EffectiveFraction: 1.0, Tone: AgyQuotaTone.Ok })
                return (false, $"3p-5h unexpected: {tp?.Window5h}");
            if (argon?.Window5h is not { ResetTimeMs: null, IsReset: false, EffectiveFraction: 1.0, Tone: AgyQuotaTone.Ok })
                return (false, $"argon-5h unexpected: {argon?.Window5h}");

            return (true, "ok");
        });

        // 9. AgyQuotaProvider 双目录监听与时间戳择优（shima-quota-sync 优先于 agy-powertools）
        RunCase("AgyQuotaProvider: 双目录优先 shima-quota-sync（同刻优先 / 较新优先 / 空缺回落）且 HasLocalInstallIn 识别 shima-quota-sync", () =>
        {
            var dir = CreateTempDir("shima-agy-dual");
            try
            {
                const long NowMs = 1_795_760_000_000L;
                var fakeProfile = Path.Combine(dir, "profile");
                var syncDir = Path.Combine(fakeProfile, ".gemini", "antigravity", "plugin_data", "shima-quota-sync");
                var legacyDir = Path.Combine(fakeProfile, ".gemini", "antigravity", "plugin_data", "agy-powertools");
                var convDir = Path.Combine(dir, "conversations");
                Directory.CreateDirectory(syncDir);
                Directory.CreateDirectory(legacyDir);
                Directory.CreateDirectory(convDir);

                if (!AgyQuotaProvider.HasLocalInstallIn(fakeProfile))
                    return (false, "HasLocalInstallIn did not recognize shima-quota-sync dir");

                static string MakeSample(long lastAtMs, double gemFrac, long resetMs) =>
                    $$"""[{"id":"acct::gemini-5h","resetTimeMs":{{resetMs}},"lastAt":{{lastAtMs}},"fraction":{{gemFrac.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]""";

                // (a) 同刻（tie）：优先主目录 shima-quota-sync (0.80 vs 0.40)
                File.WriteAllText(Path.Combine(syncDir, "quota-samples.json"), MakeSample(NowMs - 5_000, 0.80, NowMs + 3_600_000));
                File.WriteAllText(Path.Combine(legacyDir, "quota-samples.json"), MakeSample(NowMs - 5_000, 0.40, NowMs + 3_600_000));

                using var provider = new AgyQuotaProvider([syncDir, legacyDir], convDir, clockMs: () => NowMs, isHostProcessAlive: () => false);
                var snapTie = provider.RefreshNowForTest();
                var tieFrac = snapTie.Pools.Count > 0 ? snapTie.Pools[0].Window5h?.EffectiveFraction : null;
                if (tieFrac is null || Math.Abs(tieFrac.Value - 0.80) > 0.001)
                    return (false, $"tie should prefer shima-quota-sync (0.80), got {tieFrac}");

                // (b) agy-powertools 样本明显更新 -> 选更新源 (0.45)
                File.WriteAllText(Path.Combine(legacyDir, "quota-samples.json"), MakeSample(NowMs - 1_000, 0.45, NowMs + 3_600_000));
                var snapLegacyNewer = provider.RefreshNowForTest();
                var legacyFrac = snapLegacyNewer.Pools.Count > 0 ? snapLegacyNewer.Pools[0].Window5h?.EffectiveFraction : null;
                if (legacyFrac is null || Math.Abs(legacyFrac.Value - 0.45) > 0.001)
                    return (false, $"fresher legacy should win (0.45), got {legacyFrac}");

                // (c) shima-quota-sync 更新回最新 -> 切回主目录 (0.90)
                File.WriteAllText(Path.Combine(syncDir, "quota-samples.json"), MakeSample(NowMs - 500, 0.90, NowMs + 3_600_000));
                var snapSyncNewer = provider.RefreshNowForTest();
                var syncFrac = snapSyncNewer.Pools.Count > 0 ? snapSyncNewer.Pools[0].Window5h?.EffectiveFraction : null;
                if (syncFrac is null || Math.Abs(syncFrac.Value - 0.90) > 0.001)
                    return (false, $"fresher shima-quota-sync should win (0.90), got {syncFrac}");

                // (d) shima-quota-sync 损坏/清空 -> 无缝回落 agy-powertools (0.45)
                File.WriteAllText(Path.Combine(syncDir, "quota-samples.json"), "{ broken json");
                var snapFallback = provider.RefreshNowForTest();
                var fbFrac = snapFallback.Pools.Count > 0 ? snapFallback.Pools[0].Window5h?.EffectiveFraction : null;
                if (fbFrac is null || Math.Abs(fbFrac.Value - 0.45) > 0.001)
                    return (false, $"corrupt primary should fallback to legacy (0.45), got {fbFrac}");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 10. 5h 池从消耗态跨过 prevReset 恢复为未消耗 100%（resetTimeMs=null, IsReset=false）仍触发一次回满提示
        RunCase("AgyQuotaProvider: 5h 池跨过 prevReset 恢复未消耗 100%（resetTimeMs=null）触发回满提示且不重复", () =>
        {
            var dir = CreateTempDir("shima-agy-refill-nullrt");
            try
            {
                const long T0 = 1_795_760_000_000L;
                const long PrevReset = T0 + 60_000L;
                using var provider = new AgyQuotaProvider(dir, dir, clockMs: () => T0, isHostProcessAlive: () => false);

                var depletedJson = $$"""
                [
                  { "id": "acct1::gemini-5h", "resetTimeMs": {{PrevReset}}, "lastAt": {{T0 - 5_000}}, "remainingFraction": 0.42 }
                ]
                """;
                var untouchedFullJson = $$"""
                [
                  { "id": "acct1::gemini-5h", "resetTimeMs": null, "lastAt": {{PrevReset + 2_000}}, "remainingFraction": 1.0 }
                ]
                """;

                // 基线建立（不弹出提示）
                var baseline = AgyQuotaParser.ParseQuotaSamples(depletedJson, null, T0);
                var baseAct = provider.EvaluateTransitionForTest(baseline, T0);
                if (baseAct is not null)
                    return (false, $"baseline should not emit toast, got {baseAct.Id}");

                // 跨过 PrevReset 后，shima-quota-sync 写入未消耗 100%（resetTimeMs=null, IsReset=false）
                var afterReset = AgyQuotaParser.ParseQuotaSamples(untouchedFullJson, null, PrevReset + 3_000);
                var refillAct = provider.EvaluateTransitionForTest(afterReset, PrevReset + 3_000);
                if (refillAct is null || !refillAct.Id.StartsWith("agy-quota:refilled:gemini-5h:", StringComparison.Ordinal))
                    return (false, $"expected refill toast for untouched 100% pool, got {refillAct?.Id ?? "null"}");

                // 同一周期重复刷新不得再次弹出
                var dupAct = provider.EvaluateTransitionForTest(afterReset, PrevReset + 10_000);
                if (dupAct is not null)
                    return (false, $"duplicate refill toast emitted: {dupAct.Id}");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 11. 真实用户 config.json 防写隔离护栏回归
        RunCase("AppConfig: 测试进程强制拦截真实 %APPDATA%\\Shima\\config.json 写盘，IsReadOnly 与 PersistencePathOverride 正常工作", () =>
        {
            if (!AppConfig.BlockDefaultPathWritesForTests)
                return (false, "WeatherProbe 未开启 AppConfig.BlockDefaultPathWritesForTests 防写护栏");

            var defaultPath = AppConfig.DefaultFilePath;
            var existedBefore = File.Exists(defaultPath);
            var bytesBefore = existedBefore ? File.ReadAllBytes(defaultPath) : null;
            var mtimeBefore = existedBefore ? File.GetLastWriteTimeUtc(defaultPath) : (DateTime?)null;

            // (a) 未隔离的 new AppConfig() 无论同步 Save / 防抖 RequestSave / 显式 SaveToFile(DefaultFilePath) 都必须被拦截
            var bare = new AppConfig { LyricsEnabled = false };
            var blockedSave = false;
            try { bare.Save(); }
            catch (InvalidOperationException) { blockedSave = true; }
            if (!blockedSave) return (false, "bare.Save() 未拦截对真实 config.json 的写入");

            var blockedReq = false;
            try { bare.RequestSave(); }
            catch (InvalidOperationException) { blockedReq = true; }
            if (!blockedReq) return (false, "bare.RequestSave() 未在落盘/起定时器前拦截");

            var blockedDirect = false;
            try { bare.SaveToFile(defaultPath); }
            catch (InvalidOperationException) { blockedDirect = true; }
            if (!blockedDirect) return (false, "bare.SaveToFile(DefaultFilePath) 未拦截");

            // 大小写与相对路径变体也必须识别为同一路径并拦截
            var defaultVariant = Path.Combine(
                Path.GetDirectoryName(defaultPath)!,
                ".",
                Path.GetFileName(defaultPath).ToUpperInvariant());
            var blockedVariant = false;
            try { bare.SaveToFile(defaultVariant); }
            catch (InvalidOperationException) { blockedVariant = true; }
            if (!blockedVariant) return (false, "路径变体未被识别拦截");

            // (a2) UpdateService 误传未隔离的 new AppConfig() 时，CheckForUpdatesAsync 必须在写盘前拦截
            var fakeManifest = $$"""
            {
              "version": "9.9.9",
              "tag": "v9.9.9",
              "publishedAt": "2026-12-06T10:00:00Z",
              "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v9.9.9",
              "exeSha256": "{{new string('a', 64)}}",
              "exeSize": 1024,
              "urls": ["https://github.com/Miruku-H/Shima/releases/download/v9.9.9/Shima.exe"]
            }
            """;
            var (guardPubKey, guardSign) = CreateDeterministicEd25519TestSigner();
            var fakeManifestBytes = Encoding.UTF8.GetBytes(fakeManifest);
            var fakeManifestSig = guardSign(fakeManifestBytes);
            using var guardHandler = new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith(".sig", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeManifestSig) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeManifestBytes) };
            });
            using var guardSvc = new UpdateService(
                new AppConfig(),
                () => { },
                currentVersionOverride: "1.0.2",
                clockUtc: () => DateTimeOffset.UtcNow,
                customHandler: guardHandler,
                targetExeOverride: null,
                stagingRootOverride: null,
                launchHelperOverride: null);
            var blockedUpdateCheck = false;
            try
            {
                UpdateService.ManifestPublicKeyOverrideForTest = guardPubKey;
                _ = guardSvc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { blockedUpdateCheck = true; }
            finally { UpdateService.ManifestPublicKeyOverrideForTest = null; }
            if (!blockedUpdateCheck) return (false, "UpdateService.CheckForUpdatesAsync 未拦截对真实 config.json 的 RequestSave");

            // (b) IsReadOnly = true 安全静默跳过，不抛错、不写盘
            var ro = new AppConfig { IsReadOnly = true, LyricsEnabled = true };
            ro.Save();
            ro.RequestSave();
            ro.Flush();

            // (c) PersistencePathOverride 正常落盘到隔离临时文件
            var dir = CreateTempDir("shima-cfg-iso");
            try
            {
                var isoPath = Path.Combine(dir, "isolated-config.json");
                var iso = new AppConfig
                {
                    PersistencePathOverride = isoPath,
                    LyricsEnabled = true,
                    Language = UiLanguage.Zh,
                };
                iso.RequestSave();
                iso.Flush();

                if (!File.Exists(isoPath)) return (false, "PersistencePathOverride 未写入隔离文件");
                var reloaded = AppConfig.LoadFromFile(isoPath);
                if (!reloaded.LyricsEnabled || reloaded.Language != UiLanguage.Zh)
                    return (false, $"隔离文件回读不符: lyrics={reloaded.LyricsEnabled} lang={reloaded.Language}");
            }
            finally
            {
                TryDeleteDir(dir);
            }

            // (d) 确认真实 config.json 字节与时间戳毫发无损
            var existedAfter = File.Exists(defaultPath);
            if (existedBefore != existedAfter)
                return (false, $"真实 config.json 存在状态改变: {existedBefore} -> {existedAfter}");
            if (existedBefore)
            {
                var bytesAfter = File.ReadAllBytes(defaultPath);
                var mtimeAfter = File.GetLastWriteTimeUtc(defaultPath);
                if (!bytesBefore!.AsSpan().SequenceEqual(bytesAfter) || mtimeBefore != mtimeAfter)
                    return (false, "真实 config.json 内容或修改时间发生变化");
            }

            return (true, "ok");
        });

        // 12. T1: GetCurrentAppVersion / ResolveAppVersion 不硬编码旧版本，InformationalVersion 缺失时从程序集版本推导
        RunCase("UpdateService (T1): InformationalVersion 缺失时从程序集版本推导兜底，并与当前程序集/csproj 一致", () =>
        {
            var asm = typeof(UpdateService).Assembly;
            var asmVer = asm.GetName().Version;
            if (asmVer is null)
                return (false, "typeof(UpdateService).Assembly.GetName().Version 为 null");

            var expectedFromAsm = $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";
            var infoAttrVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            if (UpdateService.ResolveAppVersion(null, asmVer) != expectedFromAsm)
                return (false, $"missing InformationalVersion fallback mismatch: expected {expectedFromAsm}, got {UpdateService.ResolveAppVersion(null, asmVer)}");
            if (UpdateService.ResolveAppVersion("   ", asmVer) != expectedFromAsm)
                return (false, "whitespace InformationalVersion did not fall back to assembly version");
            if (UpdateService.ResolveAppVersion("not-a-semver", asmVer) != expectedFromAsm)
                return (false, "invalid InformationalVersion did not fall back to assembly version");
            if (UpdateService.ResolveAppVersion("2.4.1-rc.2+deadbeef", new Version(9, 9, 9, 0)) != "2.4.1-rc.2")
                return (false, "valid InformationalVersion should take precedence and strip build metadata");
            if (UpdateService.ResolveAppVersion(null, null) != "0.0.0")
                return (false, "null assemblyVersion fallback should return neutral 0.0.0");

            var current = UpdateService.GetCurrentAppVersion();
            var expectedCurrent = UpdateService.ResolveAppVersion(infoAttrVer, asmVer);
            if (current != expectedCurrent)
                return (false, $"GetCurrentAppVersion mismatch: got {current}, expected {expectedCurrent}");
            if (!UpdateService.TryParseSemVer(current, out var parsedCur)
                || parsedCur.Major != asmVer.Major
                || parsedCur.Minor != asmVer.Minor
                || parsedCur.Patch != Math.Max(0, asmVer.Build))
            {
                return (false, $"GetCurrentAppVersion ({current}) drifted from assembly version ({expectedFromAsm})");
            }

            return (true, "ok");
        });

        RunCase("U01: 就绪前退出或超时且已退出才回滚，无法确认退出时保留目标和备份", () =>
        {
            var dir = CreateTempDir("shima-upd-startup");
            try
            {
                var target = Path.Combine(dir, "Shima.exe");
                var stage = Path.Combine(dir, "stage.exe");
                var marker = Path.Combine(dir, "failure.json");
                File.WriteAllText(stage, "new");
                foreach (var scenario in new[] { "early-exit", "timeout", "still-running", "unknown", "fallback-exit" })
                {
                    File.WriteAllText(target, "old");
                    var launches = new List<string[]>();
                    var stopCount = 0;
                    var hasExited = scenario is "early-exit" or "fallback-exit";
                    var rollbackObserved = false;
                    var probe = new UpdateService.StartupProbe(
                        () => scenario == "unknown" ? throw new InvalidOperationException() : hasExited,
                        () =>
                        {
                            stopCount++;
                            hasExited = scenario == "timeout";
                            return hasExited;
                        }, TimeoutMs: 10);
                    var (ok, backup, error) = UpdateService.ApplyUpdateCore(
                        stage, target, UpdateService.ComputeFileSha256(stage), oldPid: null,
                        preserveAutoStart: true, maxBackups: 0,
                        launchCallbackOverride: (exe, args) =>
                        {
                            launches.Add(args);
                            if (File.ReadAllText(exe) == "old")
                            {
                                rollbackObserved = hasExited && File.Exists(marker) && args is ["--autostart"];
                                return true;
                            }
                            return scenario != "fallback-exit" || launches.Count > 1;
                        }, failureMarkerPathOverride: marker, startupProbeOverrideForTest: probe);

                    var expected = scenario switch
                    {
                        "early-exit" or "fallback-exit" => "startup_exited_rolled_back",
                        "timeout" => "startup_timeout_rolled_back",
                        _ => "startup_unconfirmed",
                    };
                    var notice = UpdateService.ConsumeUpdateFailureNotice(marker);
                    if (ok || error != expected || notice?.ErrorCode != expected || string.IsNullOrWhiteSpace(notice.Detail)
                        || !File.Exists(backup) || File.ReadAllText(backup) != "old")
                        return (false, $"{scenario} result={ok}/{error} notice={notice} backup={backup}");
                    if (rollbackObserved != hasExited || File.ReadAllText(target) != (hasExited ? "old" : "new")
                        || launches.Count != (scenario == "fallback-exit" ? 3 : hasExited ? 2 : 1)
                        || stopCount != (scenario is "timeout" or "still-running" ? 1 : 0))
                        return (false, $"{scenario} launched={launches.Count} rollback={rollbackObserved} stopped={stopCount}");
                    if (UpdateService.ConfirmUpdateStartup(launches[0]))
                        return (false, "late confirmation unexpectedly accepted");
                }
                return (true, "ok");
            }
            finally { TryDeleteDir(dir); }
        });

        RunCase("U01: 慢启动确认前保留标记和备份，确认后再清理，无参数及错误令牌不能确认", () =>
        {
            var dir = CreateTempDir("shima-upd-slow-start");
            try
            {
                var target = Path.Combine(dir, "Shima.exe");
                var stage = Path.Combine(dir, "stage.exe");
                var marker = Path.Combine(dir, "failure.json");
                File.WriteAllText(stage, "new");
                File.WriteAllText(target, "old");
                UpdateService.RecordUpdateFailure("stale", "previous", marker);
                if (UpdateService.ConfirmUpdateStartup([])
                    || UpdateService.ConfirmUpdateStartup(["--update-ready", "invalid"]))
                    return (false, "accepted invalid startup arguments");

                var stopped = false;
                Task<bool>? ack = null;
                var (ok, backup, error) = UpdateService.ApplyUpdateCore(
                    stage, target, null, oldPid: null, maxBackups: 0,
                    launchCallbackOverride: (_, args) =>
                    {
                        ack = Task.Run(async () =>
                        {
                            await Task.Delay(120).ConfigureAwait(false);
                            return File.Exists(marker) && Directory.GetFiles(dir, "*.backup-*").Length == 1
                                && !UpdateService.ConfirmUpdateStartup(["--update-ready", Guid.NewGuid().ToString("N")])
                                && UpdateService.ConfirmUpdateStartup(args);
                        });
                        return true;
                    },
                    failureMarkerPathOverride: marker,
                    startupProbeOverrideForTest: new(() => false, () => stopped = true, TimeoutMs: 3000));
                if (ack is null || !ack.GetAwaiter().GetResult() || stopped || !ok || error is not null
                    || File.Exists(marker) || File.Exists(backup) || File.ReadAllText(target) != "new")
                    return (false, $"startup={ok}/{error}, stopped={stopped}, stale={File.Exists(marker)}");
                return (true, "ok");
            }
            finally { TryDeleteDir(dir); }
        });

        // 13. T3-a: relaunch_failed 时仍兜底重拉新版目标 exe，持久化故障原因供下一次启动读取并保持错误码
        RunCase("ApplyUpdateCore (T3): relaunch_failed 时兜底重拉目标新版 exe、记录故障原因并保持错误码", () =>
        {
            var dir = CreateTempDir("shima-upd-t3-relaunch");
            var prevLang = Loc.Current;
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "ShimaUpdate");
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(stageDir);

                var targetExe = Path.Combine(appDir, "Shima.exe");
                var oldBytes = BuildSyntheticPePayload(seed: 101, size: 4096);
                var newBytes = BuildSyntheticPePayload(seed: 102, size: 6144);
                var newHash = ComputeSha256Hex(newBytes);
                File.WriteAllBytes(targetExe, oldBytes);

                var stagedExe = Path.Combine(stageDir, "Shima-2.0.0.exe");
                File.WriteAllBytes(stagedExe, newBytes);

                var markerPath = Path.Combine(dir, "state", "update-failure.json");
                var invocations = new List<(string Exe, string[] Args, bool MarkerExisted, bool TargetIsNew)>();

                // (a) 首次携带 --cleanup-update/--just-updated 拉起失败，第二次兜底重拉成功
                var (ok, _, err) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: true,
                    maxBackups: 3,
                    hashTargetOverrideForTest: null,
                    launchCallbackOverride: (exe, args) =>
                    {
                        var markerReady = File.Exists(markerPath);
                        var isNew = File.Exists(exe) && File.ReadAllBytes(exe).AsSpan().SequenceEqual(newBytes);
                        invocations.Add((exe, args, markerReady, isNew));
                        return invocations.Count >= 2 && UpdateService.ConfirmUpdateStartup(args);
                    },
                    fromVersion: "1.2.3",
                    replaceTargetOverrideForTest: null,
                    failureMarkerPathOverride: markerPath);

                if (ok || err != "relaunch_failed")
                    return (false, $"expected (false, relaunch_failed), got ok={ok} err={err}");
                if (invocations.Count != 2)
                    return (false, $"expected 2 launch attempts (primary + fallback), got {invocations.Count}");
                if (!string.Equals(invocations[1].Exe, Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase)
                    || !invocations[1].TargetIsNew
                    || !invocations[1].MarkerExisted)
                {
                    return (false, $"fallback relaunch did not target updated exe after persisting marker: exe={invocations[1].Exe}, isNew={invocations[1].TargetIsNew}, marker={invocations[1].MarkerExisted}");
                }
                if (!Array.Exists(invocations[1].Args, a => a == "--autostart")
                    || Array.Exists(invocations[1].Args, a => a == "--just-updated"))
                {
                    return (false, $"unexpected fallback args: {string.Join(' ', invocations[1].Args)}");
                }

                // 模拟下一次启动消费故障标记（一次性读取后删除）+ 双语文案 + 仲裁器与 UpdateService 状态同步
                var notice = UpdateService.ConsumeUpdateFailureNotice(markerPath);
                if (notice is null || notice.ErrorCode != "relaunch_failed")
                    return (false, $"expected persisted relaunch_failed notice, got {notice}");
                if (File.Exists(markerPath) || UpdateService.ConsumeUpdateFailureNotice(markerPath) is not null)
                    return (false, "failure marker was not deleted after first consumption");

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enAct = UpdateService.BuildUpdateFailureActivity(notice);
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhAct = UpdateService.BuildUpdateFailureActivity(notice);
                if (string.IsNullOrWhiteSpace(enAct.Title) || string.IsNullOrWhiteSpace(zhAct.Title)
                    || enAct.Title == zhAct.Title || !enAct.WantsMainSlot)
                {
                    return (false, $"localized failure activity invalid: en={enAct.Title}, zh={zhAct.Title}");
                }

                using var sched = new ActivityScheduler();
                var noticeProvider = new UpdateFailureNoticeProvider(notice);
                sched.Register(noticeProvider);
                noticeProvider.Publish();
                if (sched.Peek()?.Id != enAct.Id)
                    return (false, $"scheduler did not surface failure notice: {sched.Peek()?.Id}");

                using var roSvc = new UpdateService(new AppConfig { IsReadOnly = true }, () => { });
                roSvc.ApplyStartupFailureNotice(notice);
                if (roSvc.CurrentSnapshot.Status != UpdateStatus.Error
                    || roSvc.CurrentSnapshot.ErrorCode != "relaunch_failed"
                    || string.IsNullOrWhiteSpace(roSvc.CurrentSnapshot.ErrorDetail))
                {
                    return (false, $"ApplyStartupFailureNotice failed: {roSvc.CurrentSnapshot}");
                }

                // (b) 新版首次与兜底重拉均失败 -> 触发回滚旧版并再尝试拉起恢复后的旧 exe，仍返回 relaunch_failed
                // 恢复 targetExe 为旧版字节，避免复用 (a) 已升级为 newBytes 的磁盘残留状态
                File.WriteAllBytes(targetExe, oldBytes);
                var allFailAttempts = new List<(string[] Args, bool IsNew, bool IsOld)>();
                var (ok2, _, err2) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: false,
                    maxBackups: 3,
                    hashTargetOverrideForTest: null,
                    launchCallbackOverride: (exe, args) =>
                    {
                        var bytes = File.Exists(exe) ? File.ReadAllBytes(exe) : [];
                        allFailAttempts.Add((
                            args,
                            bytes.AsSpan().SequenceEqual(newBytes),
                            bytes.AsSpan().SequenceEqual(oldBytes)));
                        return false;
                    },
                    fromVersion: null,
                    replaceTargetOverrideForTest: null,
                    failureMarkerPathOverride: markerPath);

                if (ok2 || err2 != "relaunch_failed" || allFailAttempts.Count != 3)
                    return (false, $"all-fail fallback rollback mismatch: ok={ok2}, err={err2}, count={allFailAttempts.Count}");
                if (!allFailAttempts[1].IsNew || allFailAttempts[1].Args is not ["--update-ready", _]
                    || !allFailAttempts[2].IsOld || allFailAttempts[2].Args.Length != 0)
                {
                    return (false, $"expected 2nd attempt on new exe and 3rd attempt on rolled-back old exe, got 2ndNew={allFailAttempts[1].IsNew}, 3rdOld={allFailAttempts[2].IsOld}");
                }
                if (!File.ReadAllBytes(targetExe).AsSpan().SequenceEqual(oldBytes))
                    return (false, "target exe remained on non-launchable newBytes after double relaunch failure");
                var noticeAllFail = UpdateService.ConsumeUpdateFailureNotice(markerPath);
                if (noticeAllFail is null || noticeAllFail.ErrorCode != "relaunch_failed"
                    || noticeAllFail.Detail?.Contains("rolled back", StringComparison.OrdinalIgnoreCase) != true)
                {
                    return (false, $"expected rolled-back detail in failure notice, got {noticeAllFail}");
                }

                return (true, "ok");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                TryDeleteDir(dir);
            }
        });

        // 14. T3-b: replace_failed_rolled_back 时回滚旧版、重拉旧 exe、记录故障原因并保持错误码
        RunCase("ApplyUpdateCore (T3): replace_failed_rolled_back 时回滚旧版并重拉旧 exe，记录故障原因且 --just-updated 清理残留标记", () =>
        {
            var dir = CreateTempDir("shima-upd-t3-rollback");
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "ShimaUpdate");
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(stageDir);

                var targetExe = Path.Combine(appDir, "Shima.exe");
                var oldBytes = BuildSyntheticPePayload(seed: 201, size: 4096);
                var newBytes = BuildSyntheticPePayload(seed: 202, size: 8192);
                var newHash = ComputeSha256Hex(newBytes);
                File.WriteAllBytes(targetExe, oldBytes);

                var stagedExe = Path.Combine(stageDir, "Shima-2.0.1.exe");
                File.WriteAllBytes(stagedExe, newBytes);

                var markerPath = Path.Combine(dir, "state", "update-failure.json");
                var launchAttempts = 0;
                string? relaunchedExe = null;
                string[]? relaunchedArgs = null;
                byte[]? bytesAtRelaunch = null;
                var markerExistedAtRelaunch = false;

                var (ok, backupPath, err) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: true,
                    maxBackups: 3,
                    hashTargetOverrideForTest: null,
                    launchCallbackOverride: (exe, args) =>
                    {
                        launchAttempts++;
                        relaunchedExe = exe;
                        relaunchedArgs = args;
                        markerExistedAtRelaunch = File.Exists(markerPath);
                        bytesAtRelaunch = File.Exists(exe) ? File.ReadAllBytes(exe) : null;
                        return true;
                    },
                    fromVersion: "1.2.3",
                    replaceTargetOverrideForTest: (_, target) =>
                    {
                        // 先破坏目标再抛错，验证回滚一定在重拉之前完成
                        File.WriteAllBytes(target, [0x4D, 0x5A, 0x00, 0x00]);
                        throw new IOException("injected replace failure");
                    },
                    failureMarkerPathOverride: markerPath);

                if (ok || err != "replace_failed_rolled_back:IOException")
                    return (false, $"expected replace_failed_rolled_back:IOException, got ok={ok} err={err}");
                if (backupPath is null || !File.Exists(backupPath))
                    return (false, "backup file missing after rollback");
                if (launchAttempts != 1 || !string.Equals(relaunchedExe, Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
                    return (false, $"expected 1 rollback relaunch of {targetExe}, got count={launchAttempts}, exe={relaunchedExe}");
                if (bytesAtRelaunch is null || !bytesAtRelaunch.AsSpan().SequenceEqual(oldBytes))
                    return (false, "target exe was not rolled back to oldBytes before relaunch");
                if (!markerExistedAtRelaunch)
                    return (false, "failure marker was not written before rollback relaunch");
                if (relaunchedArgs is null || !Array.Exists(relaunchedArgs, a => a == "--autostart") || Array.Exists(relaunchedArgs, a => a == "--just-updated"))
                    return (false, $"unexpected rollback relaunch args: {string.Join(' ', relaunchedArgs ?? [])}");

                var notice = UpdateService.ConsumeUpdateFailureNotice(markerPath);
                if (notice is null || notice.ErrorCode != "replace_failed_rolled_back:IOException" || notice.Detail?.Contains("IOException", StringComparison.Ordinal) != true)
                    return (false, $"persisted rollback failure notice wrong: {notice}");

                // 验证 ClearUpdateFailureNotice（供 --just-updated 启动清理）与损坏标记容错消费
                UpdateService.RecordUpdateFailure("relaunch_failed", "stale", markerPath);
                UpdateService.ClearUpdateFailureNotice(markerPath);
                if (File.Exists(markerPath))
                    return (false, "ClearUpdateFailureNotice did not remove marker");

                Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
                File.WriteAllText(markerPath, "{ broken json");
                if (UpdateService.ConsumeUpdateFailureNotice(markerPath) is not null || File.Exists(markerPath))
                    return (false, "corrupted failure marker should return null and be deleted");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 15. T4: 过期更新暂存清扫（>7 天删文件、保留 <7 天与边界文件、保留当前进程文件、目录不动、暂存外文件绝不删）
        RunCase("SweepStaleStagingFiles (T4): 清扫 >7 天过期暂存文件，保留近期/当前进程文件，不删目录且绝不越界", () =>
        {
            var dir = CreateTempDir("shima-upd-t4-sweep");
            try
            {
                var stageDir = Path.Combine(dir, "ShimaUpdate");
                var siblingDir = Path.Combine(dir, "ShimaUpdateOther");
                var nestedDir = Path.Combine(stageDir, "nested-dir");
                Directory.CreateDirectory(stageDir);
                Directory.CreateDirectory(siblingDir);
                Directory.CreateDirectory(nestedDir);

                var nowUtc = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

                var oldExe = Path.Combine(stageDir, "Shima-1.0.0.exe");
                var oldBr = Path.Combine(stageDir, "Shima-1.0.1.exe.br");
                var ownOldExe = Path.Combine(stageDir, "Shima-current-proc.exe");
                var exactBoundary = Path.Combine(stageDir, "Shima-exact-7d.exe");
                var recentFile = Path.Combine(stageDir, "Shima-recent.exe");
                var nestedOldFile = Path.Combine(nestedDir, "inside-old.exe");
                var outsideParent = Path.Combine(dir, "outside-old.exe");
                var outsideSibling = Path.Combine(siblingDir, "sibling-old.exe");

                File.WriteAllText(oldExe, "old1");
                File.WriteAllText(oldBr, "old2");
                File.WriteAllText(ownOldExe, "self");
                File.WriteAllText(exactBoundary, "boundary");
                File.WriteAllText(recentFile, "recent");
                File.WriteAllText(nestedOldFile, "nested");
                File.WriteAllText(outsideParent, "outside1");
                File.WriteAllText(outsideSibling, "outside2");

                File.SetLastWriteTimeUtc(oldExe, nowUtc.AddDays(-8));
                File.SetLastWriteTimeUtc(oldBr, nowUtc.AddDays(-7).AddSeconds(-1));
                File.SetLastWriteTimeUtc(ownOldExe, nowUtc.AddDays(-15));
                File.SetLastWriteTimeUtc(exactBoundary, nowUtc.AddDays(-7));
                File.SetLastWriteTimeUtc(recentFile, nowUtc.AddDays(-2));
                File.SetLastWriteTimeUtc(nestedOldFile, nowUtc.AddDays(-20));
                File.SetLastWriteTimeUtc(outsideParent, nowUtc.AddDays(-20));
                File.SetLastWriteTimeUtc(outsideSibling, nowUtc.AddDays(-20));
                Directory.SetLastWriteTimeUtc(nestedDir, nowUtc.AddDays(-20));

                if (UpdateService.IsPathInsideUpdateTempDir(stageDir, stageDir)
                    || UpdateService.IsPathInsideUpdateTempDir(nestedDir, stageDir)
                    || UpdateService.IsPathInsideUpdateTempDir(outsideParent, stageDir)
                    || UpdateService.IsPathInsideUpdateTempDir(outsideSibling, stageDir)
                    || UpdateService.IsPathInsideUpdateTempDir(Path.Combine(stageDir, "..", "outside-old.exe"), stageDir))
                {
                    return (false, "IsPathInsideUpdateTempDir failed directory/traversal/sibling prefix safety check");
                }

                var deleted = UpdateService.SweepStaleStagingFiles(
                    stagingRootOverride: stageDir,
                    maxAgeOverride: TimeSpan.FromDays(7),
                    utcNowOverride: nowUtc,
                    currentProcessPathOverride: ownOldExe);

                if (deleted != 2)
                    return (false, $"expected 2 stale files deleted, got {deleted}");
                if (File.Exists(oldExe) || File.Exists(oldBr))
                    return (false, "stale files >7d were not deleted");
                if (!File.Exists(ownOldExe))
                    return (false, "current process file inside staging dir must not be deleted");
                if (!File.Exists(exactBoundary) || !File.Exists(recentFile))
                    return (false, "recent or exact-7d boundary files were unexpectedly deleted");
                if (!Directory.Exists(nestedDir) || !File.Exists(nestedOldFile))
                    return (false, "directory or file inside subdirectory was touched");
                if (!File.Exists(outsideParent) || !File.Exists(outsideSibling))
                    return (false, "file outside staging directory was deleted");

                var missingDeleted = UpdateService.SweepStaleStagingFiles(
                    stagingRootOverride: Path.Combine(dir, "does-not-exist"),
                    utcNowOverride: nowUtc);
                if (missingDeleted != 0)
                    return (false, $"missing staging dir should delete 0, got {missingDeleted}");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 16. F05-a: 新版首次与兜底重拉均失败时回滚至旧版并拉起旧 exe（且未提前删除历史备份）
        RunCase("ApplyUpdateCore (F05): 新版双次拉起失败后自动回滚旧版并拉起旧 exe（保持 relaunch_failed 与备份不早删）", () =>
        {
            var dir = CreateTempDir("shima-upd-f05-double-relaunch");
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "ShimaUpdate");
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(stageDir);

                var targetExe = Path.Combine(appDir, "Shima.exe");
                var oldBytes = BuildSyntheticPePayload(seed: 301, size: 4096);
                var newBytes = BuildSyntheticPePayload(seed: 302, size: 6144);
                var newHash = ComputeSha256Hex(newBytes);
                File.WriteAllBytes(targetExe, oldBytes);

                // 预置旧备份以验证 maxBackups=1 时失败路径不会在重拉前过早删掉既有备份
                var priorBackup = Path.Combine(appDir, "Shima.exe.backup-20261201-080000");
                File.WriteAllBytes(priorBackup, oldBytes);

                var stagedExe = Path.Combine(stageDir, "Shima-2.1.0.exe");
                File.WriteAllBytes(stagedExe, newBytes);
                var markerPath = Path.Combine(dir, "state", "update-failure.json");

                var attempts = new List<(string Exe, string[] Args, bool IsNew, bool IsOld, string? MarkerDetail)>();
                var (ok, backupPath, err) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: true,
                    maxBackups: 1,
                    hashTargetOverrideForTest: null,
                    launchCallbackOverride: (exe, args) =>
                    {
                        var bytes = File.Exists(exe) ? File.ReadAllBytes(exe) : [];
                        string? detail = null;
                        if (File.Exists(markerPath))
                            detail = File.ReadAllText(markerPath, Encoding.UTF8);

                        attempts.Add((
                            exe,
                            args,
                            bytes.AsSpan().SequenceEqual(newBytes),
                            bytes.AsSpan().SequenceEqual(oldBytes),
                            detail));

                        // 前两次（新版首次 + 新版兜底）均失败，第 3 次（回滚后旧版重拉）成功
                        return attempts.Count == 3;
                    },
                    fromVersion: "1.2.3",
                    replaceTargetOverrideForTest: null,
                    failureMarkerPathOverride: markerPath);

                if (ok || err != "relaunch_failed")
                    return (false, $"expected (false, relaunch_failed), got ok={ok} err={err}");
                if (backupPath is null || !File.Exists(backupPath) || !File.Exists(priorBackup))
                    return (false, "backups should not be pruned when relaunch fails and rolls back");
                if (attempts.Count != 3)
                    return (false, $"expected 3 launch attempts (primary new, fallback new, rollback old), got {attempts.Count}");

                if (!attempts[0].IsNew || !Array.Exists(attempts[0].Args, a => a == "--just-updated"))
                    return (false, "1st attempt must target new exe with --just-updated");
                if (!attempts[1].IsNew || attempts[1].Args is not ["--autostart", "--update-ready", _])
                    return (false, $"2nd attempt should target new exe with --autostart and startup handshake: {string.Join(' ', attempts[1].Args)}");
                if (!attempts[2].IsOld || attempts[2].Args.Length != 1 || attempts[2].Args[0] != "--autostart")
                    return (false, $"3rd attempt must target rolled-back old exe with --autostart: isOld={attempts[2].IsOld}");
                if (attempts[2].MarkerDetail?.Contains("rolled back", StringComparison.OrdinalIgnoreCase) != true)
                    return (false, $"failure marker was not updated with rollback detail before 3rd launch: {attempts[2].MarkerDetail}");
                if (!File.ReadAllBytes(targetExe).AsSpan().SequenceEqual(oldBytes))
                    return (false, "target exe on disk was not restored to oldBytes");

                var notice = UpdateService.ConsumeUpdateFailureNotice(markerPath);
                if (notice is null || notice.ErrorCode != "relaunch_failed"
                    || notice.Detail?.Contains("rolled back", StringComparison.OrdinalIgnoreCase) != true)
                {
                    return (false, $"consumed failure notice mismatch: {notice}");
                }

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 17. F05-b: target_hash_mismatch_rolled_back 回滚后重拉旧 exe、记录故障通知并正确映射到回滚 UI 提示
        RunCase("ApplyUpdateCore (F05): target_hash_mismatch_rolled_back 回滚旧版后重拉旧 exe 并记录故障提示", () =>
        {
            var dir = CreateTempDir("shima-upd-f05-hash-relaunch");
            var prevLang = Loc.Current;
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "ShimaUpdate");
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(stageDir);

                var targetExe = Path.Combine(appDir, "Shima.exe");
                var oldBytes = BuildSyntheticPePayload(seed: 401, size: 4096);
                var newBytes = BuildSyntheticPePayload(seed: 402, size: 6144);
                var newHash = ComputeSha256Hex(newBytes);
                File.WriteAllBytes(targetExe, oldBytes);

                var stagedExe = Path.Combine(stageDir, "Shima-2.2.0.exe");
                File.WriteAllBytes(stagedExe, newBytes);
                var markerPath = Path.Combine(dir, "state", "update-failure.json");

                var launches = new List<(string Exe, string[] Args, bool IsOld, bool MarkerReady)>();
                var (ok, backupPath, err) = UpdateService.ApplyUpdateCore(
                    stagedExePath: stagedExe,
                    targetExePath: targetExe,
                    expectedSha256: newHash,
                    oldPid: null,
                    preserveAutoStart: true,
                    maxBackups: 3,
                    hashTargetOverrideForTest: _ => new string('e', 64),
                    launchCallbackOverride: (exe, args) =>
                    {
                        var isOld = File.Exists(exe) && File.ReadAllBytes(exe).AsSpan().SequenceEqual(oldBytes);
                        launches.Add((exe, args, isOld, File.Exists(markerPath)));
                        return true;
                    },
                    fromVersion: "1.2.3",
                    replaceTargetOverrideForTest: null,
                    failureMarkerPathOverride: markerPath);

                if (ok || err != "target_hash_mismatch_rolled_back" || backupPath is null)
                    return (false, $"expected (false, target_hash_mismatch_rolled_back), got ok={ok} err={err}");
                if (launches.Count != 1 || !launches[0].IsOld || !launches[0].MarkerReady)
                    return (false, $"expected 1 relaunch of old exe with marker ready: count={launches.Count}");
                if (launches[0].Args.Length != 1 || launches[0].Args[0] != "--autostart")
                    return (false, $"unexpected rollback relaunch args: {string.Join(' ', launches[0].Args)}");
                if (!File.ReadAllBytes(targetExe).AsSpan().SequenceEqual(oldBytes))
                    return (false, "target exe was not rolled back to oldBytes");

                var notice = UpdateService.ConsumeUpdateFailureNotice(markerPath);
                if (notice is null || notice.ErrorCode != "target_hash_mismatch_rolled_back"
                    || notice.Detail?.Contains("rolled back", StringComparison.OrdinalIgnoreCase) != true)
                {
                    return (false, $"unexpected failure notice: {notice}");
                }

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var expectedEnTitle = Loc.App.UpdateRolledBackTitle;
                var enAct = UpdateService.BuildUpdateFailureActivity(notice);
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var expectedZhTitle = Loc.App.UpdateRolledBackTitle;
                var zhAct = UpdateService.BuildUpdateFailureActivity(notice);
                if (enAct.Title != expectedEnTitle || zhAct.Title != expectedZhTitle || enAct.Title == zhAct.Title)
                    return (false, $"expected UpdateRolledBackTitle for hash-mismatch rollback: en={enAct.Title}, zh={zhAct.Title}");

                using var roSvc = new UpdateService(new AppConfig { IsReadOnly = true }, () => { });
                roSvc.ApplyStartupFailureNotice(notice);
                if (roSvc.CurrentSnapshot.Status != UpdateStatus.Error
                    || roSvc.CurrentSnapshot.ErrorCode != "target_hash_mismatch_rolled_back"
                    || string.IsNullOrWhiteSpace(roSvc.CurrentSnapshot.ErrorDetail))
                {
                    return (false, $"ApplyStartupFailureNotice mismatch: {roSvc.CurrentSnapshot}");
                }

                return (true, "ok");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                TryDeleteDir(dir);
            }
        });

        // 18. T16-a: Ed25519Verifier RFC 8032 官方向量 TV1/TV2/TV3 与非规范/篡改/越界拦截
        RunCase("Ed25519Verifier (T16): RFC 8032 TV1/TV2/TV3 验签通过，篡改/S>=L/y>=p/x=0&&sign=1/错误长度均拒绝", () =>
        {
            // RFC 8032 §7.1 TEST 1 (empty message)
            var tv1Pk = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
            var tv1Msg = Array.Empty<byte>();
            var tv1Sig = Convert.FromHexString("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
            if (!Ed25519Verifier.Verify(tv1Pk, tv1Msg, tv1Sig))
                return (false, "RFC 8032 TV1 failed");

            // RFC 8032 §7.1 TEST 2 (1-byte message 0x72)
            var tv2Pk = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
            var tv2Msg = Convert.FromHexString("72");
            var tv2Sig = Convert.FromHexString("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
            if (!Ed25519Verifier.Verify(tv2Pk, tv2Msg, tv2Sig))
                return (false, "RFC 8032 TV2 failed");

            // RFC 8032 §7.1 TEST 3 (2-byte message 0xaf82)
            var tv3Pk = Convert.FromHexString("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025");
            var tv3Msg = Convert.FromHexString("af82");
            var tv3Sig = Convert.FromHexString("6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a");
            if (!Ed25519Verifier.Verify(tv3Pk, tv3Msg, tv3Sig))
                return (false, "RFC 8032 TV3 failed");

            // 验证本地测试签名辅助函数与 RFC 8032 TV1 完全一致
            var (detPk, detSign) = CreateDeterministicEd25519TestSigner();
            if (!detPk.AsSpan().SequenceEqual(tv1Pk) || !detSign(tv1Msg).AsSpan().SequenceEqual(tv1Sig))
                return (false, "deterministic RFC 8032 test signer diverged from TV1");

            // 1-bit 篡改（消息、签名 R、签名 S、公钥）
            var badMsg = (byte[])tv3Msg.Clone();
            badMsg[0] ^= 0x01;
            if (Ed25519Verifier.Verify(tv3Pk, badMsg, tv3Sig))
                return (false, "accepted 1-bit tampered message");

            var badSigR = (byte[])tv1Sig.Clone();
            badSigR[0] ^= 0x01;
            if (Ed25519Verifier.Verify(tv1Pk, tv1Msg, badSigR))
                return (false, "accepted tampered R");

            var badSigS = (byte[])tv1Sig.Clone();
            badSigS[63] ^= 0x01;
            if (Ed25519Verifier.Verify(tv1Pk, tv1Msg, badSigS))
                return (false, "accepted tampered S");

            var badPk = (byte[])tv2Pk.Clone();
            badPk[5] ^= 0x80;
            if (Ed25519Verifier.Verify(badPk, tv2Msg, tv2Sig))
                return (false, "accepted tampered public key");

            // 非规范标量 S + L >= L（防可塑性）与 S == L
            var groupOrderL = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
            var tv1S = new BigInteger(tv1Sig.AsSpan(32, 32), isUnsigned: true, isBigEndian: false);
            var malleableSig = (byte[])tv1Sig.Clone();
            WriteLittleEndian32(tv1S + groupOrderL, malleableSig.AsSpan(32, 32));
            if (Ed25519Verifier.Verify(tv1Pk, tv1Msg, malleableSig))
                return (false, "accepted malleable signature with S + L >= L");

            var exactLSig = (byte[])tv1Sig.Clone();
            WriteLittleEndian32(groupOrderL, exactLSig.AsSpan(32, 32));
            if (Ed25519Verifier.Verify(tv1Pk, tv1Msg, exactLSig))
                return (false, "accepted S == L");

            // 非规范 y == p（p = 2^255 - 19 = 0x7fff...ffed）与 x == 0 && signBit == 1（y=1, sign=1）
            var nonCanonicalY = new byte[32];
            Array.Fill(nonCanonicalY, (byte)0xFF);
            nonCanonicalY[0] = 0xED;
            nonCanonicalY[31] = 0x7F;
            if (Ed25519Verifier.Verify(nonCanonicalY, tv1Msg, tv1Sig))
                return (false, "accepted non-canonical y >= p in public key");

            var badZeroSignPk = new byte[32];
            badZeroSignPk[0] = 0x01;
            badZeroSignPk[31] = 0x80;
            if (Ed25519Verifier.Verify(badZeroSignPk, tv1Msg, tv1Sig))
                return (false, "accepted x == 0 with signBit == 1");

            // 错误长度
            if (Ed25519Verifier.Verify(tv1Pk[..31], tv1Msg, tv1Sig)
                || Ed25519Verifier.Verify(new byte[33], tv1Msg, tv1Sig)
                || Ed25519Verifier.Verify(tv1Pk, tv1Msg, tv1Sig[..63])
                || Ed25519Verifier.Verify(tv1Pk, tv1Msg, new byte[65]))
            {
                return (false, "accepted invalid key or signature length");
            }

            return (true, "ok");
        });

        // 19. T16-b: 钉扎公钥指纹核对 + 真实 site/update.json & site/update.json.sig 验签
        RunCase("UpdateService (T16): PinnedManifestPublicKeyBase64 指纹一致且真实现场清单 site/update.json(.sig) 验签通过", () =>
        {
            if (UpdateService.ManifestPublicKeyOverrideForTest is not null)
                return (false, "ManifestPublicKeyOverrideForTest leaked non-null state");

            var expectedBase64 = "gVTPSxs0rZ3O7O6Sgm/Yhbt8OfxGWWbg9O/Y7Qh0kdg=";
            var expectedHex = "8154cf4b1b34ad9dceecee92826fd885bb7c39fc465966e0f4efd8ed087491d8";
            var expectedSpkiSha256 = "7446eb68be9c4c048e0604e244bdfbe23c5e622b92e4518195f1192eac2c8bc5";

            if (!string.Equals(UpdateService.PinnedManifestPublicKeyBase64, expectedBase64, StringComparison.Ordinal))
                return (false, $"pinned Base64 mismatch: {UpdateService.PinnedManifestPublicKeyBase64}");

            var rawPub = Convert.FromBase64String(UpdateService.PinnedManifestPublicKeyBase64);
            if (rawPub.Length != 32)
                return (false, $"pinned key length={rawPub.Length}");

            var actualHex = Convert.ToHexString(rawPub).ToLowerInvariant();
            if (actualHex != expectedHex)
                return (false, $"pinned Hex mismatch: {actualHex}");

            byte[] spkiPrefix = Convert.FromHexString("302a300506032b6570032100");
            byte[] spkiDer = [.. spkiPrefix, .. rawPub];
            var actualSpkiFp = Convert.ToHexString(SHA256.HashData(spkiDer)).ToLowerInvariant();
            if (actualSpkiFp != expectedSpkiSha256)
                return (false, $"pinned SPKI SHA-256 mismatch: {actualSpkiFp}");

            var repoRoot = TryFindRepoRootWithSignedSite();
            if (repoRoot is not null)
            {
                var manifestBytes = File.ReadAllBytes(Path.Combine(repoRoot, "site", "update.json"));
                var sigBytes = File.ReadAllBytes(Path.Combine(repoRoot, "site", "update.json.sig"));
                if (sigBytes.Length != 64)
                    return (false, $"site/update.json.sig length={sigBytes.Length}");
                if (!Ed25519Verifier.Verify(rawPub, manifestBytes, sigBytes))
                    return (false, "real site/update.json failed Ed25519 verification with pinned key");

                var tampered = (byte[])manifestBytes.Clone();
                tampered[0] ^= 0x01;
                if (Ed25519Verifier.Verify(rawPub, tampered, sigBytes))
                    return (false, "tampered site/update.json unexpectedly verified");

                if (UpdateService.ParseManifestJson(Encoding.UTF8.GetString(manifestBytes)) is null)
                    return (false, "real site/update.json failed ParseManifestJson");
            }

            return (true, "ok");
        });

        // 20. T16-c: UpdateService 严格验签流（成功 / 1字节篡改->signature_invalid / 缺.sig不降级->signature_missing / 畸形.sig->signature_invalid）
        RunCase("UpdateService (T16): 强验签流成功、篡改1字节报 signature_invalid、缺失 .sig 拒降级 GitHub API 并报 signature_missing", () =>
        {
            var dir = CreateTempDir("shima-upd-t16-sig");
            var prevLang = Loc.Current;
            AppConfig? cfg = null;
            try
            {
                var (testPubKey, signWithTestKey) = CreateDeterministicEd25519TestSigner();
                UpdateService.ManifestPublicKeyOverrideForTest = testPubKey;

                var fakePayload = BuildSyntheticPePayload(seed: 77, size: 16 * 1024);
                var fakeSha = ComputeSha256Hex(fakePayload);
                var validManifestJson = $$"""
                {
                  "version": "2.0.0",
                  "tag": "v2.0.0",
                  "publishedAt": "2026-12-08T01:00:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v2.0.0",
                  "notesZh": "签名更新",
                  "notesEn": "Signed update",
                  "exeSha256": "{{fakeSha}}",
                  "exeSize": {{fakePayload.Length}},
                  "urls": ["https://github.com/Miruku-H/Shima/releases/download/v2.0.0/Shima.exe"]
                }
                """;
                var validBytes = Encoding.UTF8.GetBytes(validManifestJson);
                var validSig = signWithTestKey(validBytes);
                var ghTrapJson = """
                {
                  "tag_name": "v9.9.9",
                  "draft": false,
                  "prerelease": false,
                  "html_url": "https://github.com/Miruku-H/Shima/releases/tag/v9.9.9",
                  "body": "unsigned trap",
                  "assets": []
                }
                """;

                var scenario = "valid";
                using var handler = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    if (u == UpdateService.FallbackGithubReleaseUrl)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ghTrapJson, Encoding.UTF8, "application/json") };

                    if (u == UpdateService.PrimaryManifestUrl)
                    {
                        if (scenario == "tamper-json")
                        {
                            var tampered = (byte[])validBytes.Clone();
                            tampered[validBytes.Length / 2] ^= 0x01;
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) };
                        }
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validBytes) };
                    }

                    if (u == UpdateService.PrimaryManifestUrl + ".sig")
                    {
                        return scenario switch
                        {
                            "missing-sig" => new HttpResponseMessage(HttpStatusCode.NotFound),
                            "short-sig" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validSig[..63]) },
                            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validSig) },
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                var cfgPath = Path.Combine(dir, "cfg-t16.json");
                cfg = new AppConfig { PersistencePathOverride = cfgPath };
                using var svc = new UpdateService(
                    cfg,
                    () => { },
                    currentVersionOverride: "1.2.4",
                    clockUtc: () => DateTimeOffset.UtcNow,
                    customHandler: handler,
                    targetExeOverride: null,
                    stagingRootOverride: null,
                    launchHelperOverride: null);

                // (a) 有效签名通过
                var okSnap = svc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                if (okSnap.Status != UpdateStatus.Available || okSnap.ErrorCode is not null || okSnap.AvailableUpdate?.Version != "2.0.0")
                    return (false, $"expected valid signed update v2.0.0, got {okSnap.Status}/{okSnap.ErrorCode}");

                // (b) 1 字节篡改 -> signature_invalid
                scenario = "tamper-json";
                var tamperSnap = svc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                if (tamperSnap.Status != UpdateStatus.Error || tamperSnap.ErrorCode != "signature_invalid")
                    return (false, $"expected signature_invalid on tampered manifest, got {tamperSnap.Status}/{tamperSnap.ErrorCode}");

                // (c) 缺失 .sig（即使 GitHub Releases API 返回 HTTP 200）-> 拒绝降级并返回 signature_missing
                scenario = "missing-sig";
                handler.RequestedUris.Clear();
                var missSnap = svc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                if (missSnap.Status != UpdateStatus.Error || missSnap.ErrorCode != "signature_missing")
                    return (false, $"expected signature_missing on missing .sig, got {missSnap.Status}/{missSnap.ErrorCode}");
                if (handler.RequestedUris.Exists(u => u.AbsoluteUri == UpdateService.FallbackGithubReleaseUrl))
                    return (false, "downgraded to unsigned FallbackGithubReleaseUrl when .sig was missing");

                // (d) 畸形长度 .sig (63 bytes) -> signature_invalid
                scenario = "short-sig";
                var shortSnap = svc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                if (shortSnap.Status != UpdateStatus.Error || shortSnap.ErrorCode != "signature_invalid")
                    return (false, $"expected signature_invalid on 63-byte .sig, got {shortSnap.Status}/{shortSnap.ErrorCode}");

                // (e) 双语签名失败提示文案校验
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enSigMsg = Loc.Settings.AboutUpdateSignatureFailed;
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhSigMsg = Loc.Settings.AboutUpdateSignatureFailed;
                if (string.IsNullOrWhiteSpace(enSigMsg) || string.IsNullOrWhiteSpace(zhSigMsg) || enSigMsg == zhSigMsg)
                    return (false, $"AboutUpdateSignatureFailed localization invalid: en={enSigMsg}, zh={zhSigMsg}");

                return (true, "ok");
            }
            finally
            {
                try { cfg?.Flush(); } catch { }
                Loc.SetLanguage(prevLang, notify: false);
                UpdateService.ManifestPublicKeyOverrideForTest = null;
                TryDeleteDir(dir);
            }
        });

        // 21. T16-d: 直链 .exe SHA-256 不匹配立即删除暂存文件并返回 hash_mismatch
        RunCase("UpdateService (T16): 直链 .exe 下载 SHA-256 不匹配时立即清理暂存文件并返回 hash_mismatch", () =>
        {
            var dir = CreateTempDir("shima-upd-t16-exehash");
            AppConfig? cfg = null;
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "stage");
                Directory.CreateDirectory(appDir);
                var targetExe = Path.Combine(appDir, "Shima.exe");
                File.WriteAllBytes(targetExe, BuildSyntheticPePayload(seed: 3, size: 4096));

                var expectedExe = BuildSyntheticPePayload(seed: 88, size: 32 * 1024);
                var expectedSha = ComputeSha256Hex(expectedExe);
                var tamperedExe = (byte[])expectedExe.Clone();
                tamperedExe[128] ^= 0xFF;

                var (testPubKey, signWithTestKey) = CreateDeterministicEd25519TestSigner();
                UpdateService.ManifestPublicKeyOverrideForTest = testPubKey;

                var manifestJson = $$"""
                {
                  "version": "2.0.1",
                  "tag": "v2.0.1",
                  "publishedAt": "2026-12-08T01:05:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v2.0.1",
                  "notesZh": "v2.0.1",
                  "notesEn": "v2.0.1",
                  "exeSha256": "{{expectedSha}}",
                  "exeSize": {{expectedExe.Length}},
                  "urls": ["https://github.com/Miruku-H/Shima/releases/download/v2.0.1/Shima.exe"]
                }
                """;
                var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
                var manifestSig = signWithTestKey(manifestBytes);

                using var handler = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    if (u == UpdateService.PrimaryManifestUrl)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestBytes) };
                    if (u == UpdateService.PrimaryManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestSig) };
                    if (u.EndsWith("Shima.exe", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tamperedExe) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                cfg = new AppConfig { PersistencePathOverride = Path.Combine(dir, "cfg.json") };
                using var svc = new UpdateService(
                    cfg,
                    () => { },
                    currentVersionOverride: "1.2.4",
                    clockUtc: () => DateTimeOffset.UtcNow,
                    customHandler: handler,
                    targetExeOverride: targetExe,
                    stagingRootOverride: stageDir,
                    launchHelperOverride: (_, _) => false);

                var dlSnap = svc.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                if (dlSnap.Status != UpdateStatus.Error || dlSnap.ErrorCode != "hash_mismatch")
                    return (false, $"expected hash_mismatch on tampered exe download, got {dlSnap.Status}/{dlSnap.ErrorCode}");
                if (Directory.Exists(stageDir) && Directory.GetFiles(stageDir).Length != 0)
                    return (false, "temp staged file was not deleted after exe hash_mismatch");

                return (true, "ok");
            }
            finally
            {
                try { cfg?.Flush(); } catch { }
                UpdateService.ManifestPublicKeyOverrideForTest = null;
                TryDeleteDir(dir);
            }
        });

        RunCase("UpdateService: 国内/海外/校园网白名单自动下载选路、旧清单镜像补全与零重复回落", () =>
        {
            var cnDirect = UpdateService.ShouldPreferDomesticMirror("shima.miruku.tech", preferProxy: false, isChinaEnvironment: true);
            var cnNullHost = UpdateService.ShouldPreferDomesticMirror(null, preferProxy: false, isChinaEnvironment: true);
            var cnCampusBlocked = UpdateService.ShouldPreferDomesticMirror("github.com", preferProxy: false, isChinaEnvironment: true);
            var overseas = UpdateService.ShouldPreferDomesticMirror("shima.miruku.tech", preferProxy: false, isChinaEnvironment: false);
            if (!cnDirect || !cnNullHost || cnCampusBlocked || overseas)
                return (false, $"route mismatch: cn={cnDirect}/{cnNullHost}, campus={cnCampusBlocked}, overseas={overseas}");

            var mX64 = UpdateService.TryBuildDomesticMirrorUrl("https://github.com/Miruku-H/Shima/releases/download/v1.4.0/Shima.exe");
            var mArm = UpdateService.TryBuildDomesticMirrorUrl("https://github.com/Miruku-H/Shima/releases/download/v1.4.0/Shima-arm64.exe");
            var mBadRepo = UpdateService.TryBuildDomesticMirrorUrl("https://github.com/other/Shima/releases/download/v1.4.0/Shima.exe");
            var mBadAsset = UpdateService.TryBuildDomesticMirrorUrl("https://github.com/Miruku-H/Shima/releases/download/v1.4.0/evil.exe");
            if (mX64 != "https://shima.miruku.tech/download/v1.4.0/Shima.exe"
                || mArm != "https://shima.miruku.tech/download/v1.4.0/Shima-arm64.exe"
                || mBadRepo is not null
                || mBadAsset is not null)
            {
                return (false, $"mirror synthesis mismatch: x64={mX64}, arm={mArm}, badRepo={mBadRepo}, badAsset={mBadAsset}");
            }

            var sha = new string('a', 64);
            var singleGhInfo = new UpdateInfo(
                "1.4.1", "v1.4.1", null,
                "https://github.com/Miruku-H/Shima/releases/tag/v1.4.1",
                "zh", "en", sha, 1000, null, 0,
                ["https://github.com/Miruku-H/Shima/releases/download/v1.4.1/Shima.exe"]);

            var cnCands = UpdateService.SelectDownloadCandidates(singleGhInfo, preferDomesticMirror: true, synthesizeDomesticMirror: true);
            var globalCands = UpdateService.SelectDownloadCandidates(singleGhInfo, preferDomesticMirror: false, synthesizeDomesticMirror: true);
            if (cnCands.Count != 2
                || !cnCands[0].Url.StartsWith("https://shima.miruku.tech/download/v1.4.1/", StringComparison.Ordinal)
                || !cnCands[1].Url.StartsWith("https://github.com/Miruku-H/Shima/releases/download/v1.4.1/", StringComparison.Ordinal))
            {
                return (false, $"cn candidates wrong: {string.Join(", ", cnCands.Select(c => c.Url))}");
            }
            if (globalCands.Count != 2
                || !globalCands[0].Url.StartsWith("https://github.com/Miruku-H/Shima/releases/download/v1.4.1/", StringComparison.Ordinal)
                || !globalCands[1].Url.StartsWith("https://shima.miruku.tech/download/v1.4.1/", StringComparison.Ordinal))
            {
                return (false, $"global candidates wrong: {string.Join(", ", globalCands.Select(c => c.Url))}");
            }

            var dualInfo = singleGhInfo with
            {
                Urls =
                [
                    "https://shima.miruku.tech/download/v1.4.1/Shima.exe",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.4.1/Shima.exe",
                ],
            };
            var dedup = UpdateService.SelectDownloadCandidates(dualInfo, preferDomesticMirror: true, synthesizeDomesticMirror: true);
            if (dedup.Count != 2)
                return (false, $"dual manifest duplicated urls: count={dedup.Count}");

            return (true, "ok");
        });

        // 23. 新格式签名清单（含 setupSize/setupSha256 + brSize/brSha256 + 四链 URL）：Brotli 压缩包端到端校验还原哈希
        RunCase("UpdateService: 新格式分发清单（含 setup*/br* 四链）验签通过并优先 .br 校验还原精确 .exe 哈希", () =>
        {
            var dir = CreateTempDir("shima-upd-dist-br");
            AppConfig? cfg = null;
            try
            {
                var appDir = Path.Combine(dir, "app");
                var stageDir = Path.Combine(dir, "stage");
                Directory.CreateDirectory(appDir);
                var targetExe = Path.Combine(appDir, "Shima.exe");
                File.WriteAllBytes(targetExe, BuildSyntheticPePayload(seed: 11, size: 4096));

                // 构造可高度压缩的合法 PE 载荷（brSize < exeSize）
                var rawExe = new byte[96 * 1024];
                Array.Copy(BuildSyntheticPePayload(seed: 22, size: 512), rawExe, 512);
                for (var i = 512; i < rawExe.Length; i++) rawExe[i] = (byte)((i / 64) % 16);
                var exeSha = ComputeSha256Hex(rawExe);
                var brBytes = CompressBrotli(rawExe);
                var brSha = ComputeSha256Hex(brBytes);
                var setupSha = ComputeSha256Hex(Encoding.UTF8.GetBytes("synthetic-setup-installer"));
                if (!(brBytes.Length < rawExe.Length))
                    return (false, $"expected compressed size < raw size ({brBytes.Length} vs {rawExe.Length})");

                var (testPubKey, signWithTestKey) = CreateDeterministicEd25519TestSigner();
                UpdateService.ManifestPublicKeyOverrideForTest = testPubKey;

                var manifestJson = $$"""
                {
                  "version": "1.5.1",
                  "tag": "v1.5.1",
                  "publishedAt": "2026-12-21T01:00:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v1.5.1",
                  "notesZh": "支持安装包与 Brotli 压缩更新",
                  "notesEn": "Adds installer and Brotli compressed updates",
                  "exeSha256": "{{exeSha}}",
                  "exeSize": {{rawExe.Length}},
                  "brSha256": "{{brSha}}",
                  "brSize": {{brBytes.Length}},
                  "setupSha256": "{{setupSha}}",
                  "setupSize": 58540618,
                  "urls": [
                    "https://shima.miruku.tech/download/v1.5.1/Shima.exe.br",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.5.1/Shima.exe.br",
                    "https://shima.miruku.tech/download/v1.5.1/Shima.exe",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.5.1/Shima.exe"
                  ]
                }
                """;
                var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
                var manifestSig = signWithTestKey(manifestBytes);

                var requestedUrls = new List<string>();
                using var handler = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    requestedUrls.Add(u);
                    if (u == UpdateService.PrimaryManifestUrl)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestBytes) };
                    if (u == UpdateService.PrimaryManifestUrl + ".sig")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestSig) };
                    if (u.EndsWith("/Shima.exe.br", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(brBytes) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                string? launchedExePath = null;
                string? launchedExeSha = null;
                var shutdownRequested = false;

                cfg = new AppConfig { PersistencePathOverride = Path.Combine(dir, "cfg.json") };
                using var svc = new UpdateService(
                    cfg,
                    () => shutdownRequested = true,
                    currentVersionOverride: "1.5.0",
                    clockUtc: () => DateTimeOffset.UtcNow,
                    customHandler: handler,
                    targetExeOverride: targetExe,
                    stagingRootOverride: stageDir,
                    launchHelperOverride: (exePath, _) =>
                    {
                        launchedExePath = exePath;
                        launchedExeSha = UpdateService.ComputeFileSha256(exePath);
                        return true;
                    });

                var checkSnap = svc.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                if (checkSnap.Status != UpdateStatus.Available || checkSnap.TotalBytes != brBytes.Length)
                    return (false, $"expected Available with TotalBytes={brBytes.Length}, got {checkSnap.Status}/{checkSnap.TotalBytes}");

                var dlSnap = svc.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                if (dlSnap.Status != UpdateStatus.Applying || !shutdownRequested)
                    return (false, $"expected Applying + shutdown, got {dlSnap.Status}, shutdown={shutdownRequested}, err={dlSnap.ErrorCode}:{dlSnap.ErrorDetail}");

                if (!string.Equals(launchedExeSha, exeSha, StringComparison.Ordinal))
                    return (false, $"restored exe sha mismatch: got={launchedExeSha}, expected={exeSha}");

                if (requestedUrls.Exists(u => u.EndsWith("/Shima.exe", StringComparison.Ordinal)))
                    return (false, "unexpectedly downloaded raw Shima.exe when Shima.exe.br succeeded");

                if (Directory.GetFiles(stageDir, "*.br").Length != 0)
                    return (false, "temporary .exe.br archive was not cleaned after decompression");

                return (true, $"ok (br={brBytes.Length}B -> exe={rawExe.Length}B, staged={Path.GetFileName(launchedExePath)})");
            }
            finally
            {
                try { cfg?.Flush(); } catch { }
                UpdateService.ManifestPublicKeyOverrideForTest = null;
                TryDeleteDir(dir);
            }
        });

        // 24. Brotli 失败自动回落原 .exe（404 与损坏包两类故障）+ 旧版无 br/setup 签名清单向后兼容
        RunCase("UpdateService: .br 404/损坏自动回落原始 .exe 校验通过，且兼容旧版仅 .exe 签名清单", () =>
        {
            var dir = CreateTempDir("shima-upd-dist-fallback");
            AppConfig? cfg1 = null, cfg2 = null, cfg3 = null;
            try
            {
                var (testPubKey, signWithTestKey) = CreateDeterministicEd25519TestSigner();
                UpdateService.ManifestPublicKeyOverrideForTest = testPubKey;

                var rawExe = BuildSyntheticPePayload(seed: 33, size: 32 * 1024);
                var exeSha = ComputeSha256Hex(rawExe);
                var brBytes = CompressBrotli(rawExe);
                var brSha = ComputeSha256Hex(brBytes);
                var corruptBr = (byte[])brBytes.Clone();
                corruptBr[corruptBr.Length / 2] ^= 0x5A;

                var newManifestJson = $$"""
                {
                  "version": "1.5.1",
                  "tag": "v1.5.1",
                  "publishedAt": "2026-12-21T01:05:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v1.5.1",
                  "notesZh": "v1.5.1",
                  "notesEn": "v1.5.1",
                  "exeSha256": "{{exeSha}}",
                  "exeSize": {{rawExe.Length}},
                  "brSha256": "{{brSha}}",
                  "brSize": {{brBytes.Length}},
                  "setupSha256": "{{new string('c', 64)}}",
                  "setupSize": 58000000,
                  "urls": [
                    "https://shima.miruku.tech/download/v1.5.1/Shima.exe.br",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.5.1/Shima.exe.br",
                    "https://shima.miruku.tech/download/v1.5.1/Shima.exe",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.5.1/Shima.exe"
                  ]
                }
                """;
                var newManifestBytes = Encoding.UTF8.GetBytes(newManifestJson);
                var newManifestSig = signWithTestKey(newManifestBytes);

                var oldManifestJson = $$"""
                {
                  "version": "1.5.1",
                  "tag": "v1.5.1",
                  "publishedAt": "2026-12-21T01:05:00Z",
                  "releaseUrl": "https://github.com/Miruku-H/Shima/releases/tag/v1.5.1",
                  "notesZh": "legacy",
                  "notesEn": "legacy",
                  "exeSha256": "{{exeSha}}",
                  "exeSize": {{rawExe.Length}},
                  "brSha256": null,
                  "brSize": 0,
                  "urls": [
                    "https://shima.miruku.tech/download/v1.5.1/Shima.exe",
                    "https://github.com/Miruku-H/Shima/releases/download/v1.5.1/Shima.exe"
                  ]
                }
                """;
                var oldManifestBytes = Encoding.UTF8.GetBytes(oldManifestJson);
                var oldManifestSig = signWithTestKey(oldManifestBytes);

                var appDir = Path.Combine(dir, "app");
                Directory.CreateDirectory(appDir);
                var targetExe = Path.Combine(appDir, "Shima.exe");
                File.WriteAllBytes(targetExe, BuildSyntheticPePayload(seed: 1, size: 4096));

                // (a) 所有 .br 返回 404 -> 自动回落原始 .exe 成功
                var stageA = Path.Combine(dir, "stage-a");
                var reqA = new List<string>();
                using var handlerA = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    reqA.Add(u);
                    if (u == UpdateService.PrimaryManifestUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newManifestBytes) };
                    if (u == UpdateService.PrimaryManifestUrl + ".sig") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newManifestSig) };
                    if (u.EndsWith("/Shima.exe.br", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (u.EndsWith("/Shima.exe", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(rawExe) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });
                string? shaA = null;
                cfg1 = new AppConfig { PersistencePathOverride = Path.Combine(dir, "cfg-a.json") };
                using (var svcA = new UpdateService(cfg1, () => { }, "1.5.0", () => DateTimeOffset.UtcNow, handlerA, targetExe, stageA,
                    (p, _) => { shaA = UpdateService.ComputeFileSha256(p); return true; }))
                {
                    var snapA = svcA.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                    if (snapA.Status != UpdateStatus.Applying || shaA != exeSha)
                        return (false, $"(a) 404 fallback failed: {snapA.Status}/{snapA.ErrorCode}, sha={shaA}");
                    if (reqA.Count(u => u.EndsWith("/Shima.exe.br", StringComparison.Ordinal)) != 2
                        || !reqA.Exists(u => u.EndsWith("/Shima.exe", StringComparison.Ordinal)))
                        return (false, $"(a) unexpected fallback sequence: {string.Join(", ", reqA)}");
                }

                // (b) 两个 .br 均返回篡改/损坏载荷 -> 清理临时文件后自动回落原始 .exe 成功
                var stageB = Path.Combine(dir, "stage-b");
                using var handlerB = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    if (u == UpdateService.PrimaryManifestUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newManifestBytes) };
                    if (u == UpdateService.PrimaryManifestUrl + ".sig") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(newManifestSig) };
                    if (u.EndsWith("/Shima.exe.br", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corruptBr) };
                    if (u.EndsWith("/Shima.exe", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(rawExe) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });
                string? shaB = null;
                cfg2 = new AppConfig { PersistencePathOverride = Path.Combine(dir, "cfg-b.json") };
                using (var svcB = new UpdateService(cfg2, () => { }, "1.5.0", () => DateTimeOffset.UtcNow, handlerB, targetExe, stageB,
                    (p, _) => { shaB = UpdateService.ComputeFileSha256(p); return true; }))
                {
                    var snapB = svcB.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                    if (snapB.Status != UpdateStatus.Applying || shaB != exeSha)
                        return (false, $"(b) corrupt .br fallback failed: {snapB.Status}/{snapB.ErrorCode}, sha={shaB}");
                    if (Directory.GetFiles(stageB, "*.br").Length != 0)
                        return (false, "(b) corrupt .br temp file leaked in staging dir");
                }

                // (c) 旧版仅 .exe 签名清单（brSha256=null, 无 setup*）-> 跳过 .br 直接下载 .exe
                var stageC = Path.Combine(dir, "stage-c");
                var reqC = new List<string>();
                using var handlerC = new StubHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    reqC.Add(u);
                    if (u == UpdateService.PrimaryManifestUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(oldManifestBytes) };
                    if (u == UpdateService.PrimaryManifestUrl + ".sig") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(oldManifestSig) };
                    if (u.EndsWith("/Shima.exe", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(rawExe) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });
                string? shaC = null;
                cfg3 = new AppConfig { PersistencePathOverride = Path.Combine(dir, "cfg-c.json") };
                using (var svcC = new UpdateService(cfg3, () => { }, "1.5.0", () => DateTimeOffset.UtcNow, handlerC, targetExe, stageC,
                    (p, _) => { shaC = UpdateService.ComputeFileSha256(p); return true; }))
                {
                    var chkC = svcC.CheckForUpdatesAsync(force: true).GetAwaiter().GetResult();
                    if (chkC.Status != UpdateStatus.Available || chkC.TotalBytes != rawExe.Length)
                        return (false, $"(c) legacy manifest check failed: {chkC.Status}/{chkC.TotalBytes}");
                    var snapC = svcC.DownloadAndApplyUpdateAsync().GetAwaiter().GetResult();
                    if (snapC.Status != UpdateStatus.Applying || shaC != exeSha)
                        return (false, $"(c) legacy manifest download failed: {snapC.Status}/{snapC.ErrorCode}");
                    if (reqC.Exists(u => u.EndsWith(".br", StringComparison.OrdinalIgnoreCase)))
                        return (false, "(c) legacy manifest unexpectedly requested .br");
                }

                return (true, "ok (404 fallback + corrupt-br fallback + legacy manifest compat)");
            }
            finally
            {
                try { cfg1?.Flush(); cfg2?.Flush(); cfg3?.Flush(); } catch { }
                UpdateService.ManifestPublicKeyOverrideForTest = null;
                TryDeleteDir(dir);
            }
        });

        Console.WriteLine($"UpdateServiceTests 汇总：{passed} 通过，{failed} 失败");
        return failed == 0;
    }

    private static string? TryFindRepoRootWithSignedSite()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "site", "update.json"))
                    && File.Exists(Path.Combine(dir.FullName, "site", "update.json.sig")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static (byte[] PublicKey32, Func<byte[], byte[]> Sign) CreateDeterministicEd25519TestSigner()
    {
        // RFC 8032 §7.1 TEST 1 deterministic seed (strictly for offline unit tests)
        var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var p = (BigInteger.One << 255) - 19;
        var l = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
        BigInteger Mod(BigInteger v) { var r = v % p; return r.Sign < 0 ? r + p : r; }
        var d = Mod(-121665 * BigInteger.ModPow(121666, p - 2, p));
        var twoD = Mod(2 * d);
        var bx = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202", CultureInfo.InvariantCulture);
        var by = Mod(4 * BigInteger.ModPow(5, p - 2, p));
        var basePt = (X: bx, Y: by, Z: BigInteger.One, T: Mod(bx * by));

        (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) Add(
            (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) p1,
            (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) p2)
        {
            var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
            var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
            var c = Mod(Mod(p1.T * twoD) * p2.T);
            var dd = Mod((p1.Z << 1) * p2.Z);
            var e = Mod(b - a);
            var f = Mod(dd - c);
            var g = Mod(dd + c);
            var h = Mod(b + a);
            return (Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) Dbl(
            (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) p1)
        {
            var a = Mod(p1.X * p1.X);
            var b = Mod(p1.Y * p1.Y);
            var c = Mod((p1.Z * p1.Z) << 1);
            var h = Mod(a + b);
            var xy = Mod(p1.X + p1.Y);
            var e = Mod(h - (xy * xy));
            var g = Mod(a - b);
            var f = Mod(c + g);
            return (Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) Mul(BigInteger k)
        {
            var res = (X: BigInteger.Zero, Y: BigInteger.One, Z: BigInteger.One, T: BigInteger.Zero);
            var cur = basePt;
            while (k > 0)
            {
                if (!k.IsEven) res = Add(res, cur);
                k >>= 1;
                if (k > 0) cur = Dbl(cur);
            }
            return res;
        }

        byte[] EncodePoint((BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) pt)
        {
            var zInv = BigInteger.ModPow(Mod(pt.Z), p - 2, p);
            var x = Mod(pt.X * zInv);
            var y = Mod(pt.Y * zInv);
            var outBytes = new byte[32];
            WriteLittleEndian32(y, outBytes);
            if (!x.IsEven) outBytes[31] |= 0x80;
            return outBytes;
        }

        var hSeed = SHA512.HashData(seed);
        hSeed[0] &= 248;
        hSeed[31] &= 127;
        hSeed[31] |= 64;
        var aScalar = new BigInteger(hSeed.AsSpan(0, 32), isUnsigned: true, isBigEndian: false);
        var prefix = hSeed.AsSpan(32, 32).ToArray();
        var pub32 = EncodePoint(Mul(aScalar));

        byte[] Sign(byte[] message)
        {
            byte[] rHash;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
            {
                sha.AppendData(prefix);
                sha.AppendData(message);
                rHash = sha.GetHashAndReset();
            }

            var r = new BigInteger(rHash, isUnsigned: true, isBigEndian: false) % l;
            var rEnc = EncodePoint(Mul(r));

            byte[] kHash;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
            {
                sha.AppendData(rEnc);
                sha.AppendData(pub32);
                sha.AppendData(message);
                kHash = sha.GetHashAndReset();
            }

            var k = new BigInteger(kHash, isUnsigned: true, isBigEndian: false) % l;
            var s = (r + (k * aScalar)) % l;
            var sig64 = new byte[64];
            rEnc.CopyTo(sig64, 0);
            WriteLittleEndian32(s, sig64.AsSpan(32, 32));
            return sig64;
        }

        return (pub32, Sign);
    }

    private static void WriteLittleEndian32(BigInteger value, Span<byte> dest)
    {
        dest.Clear();
        value.TryWriteBytes(dest, out _, isUnsigned: true, isBigEndian: false);
    }

    private static byte[] BuildSyntheticPePayload(int seed, int size)
    {
        var bytes = new byte[size];
        var rng = new Random(seed);
        rng.NextBytes(bytes);
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        // 最小 PE 头：e_lfanew → "PE\0\0" + 本机架构的 Machine，过 IsExecutableForRid
        if (size >= 0x100)
        {
            BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
            bytes[0x80] = (byte)'P'; bytes[0x81] = (byte)'E'; bytes[0x82] = 0; bytes[0x83] = 0;
            BitConverter.GetBytes(UpdateService.ExpectedPeMachine(UpdateService.CurrentArtifactRid)).CopyTo(bytes, 0x84);
        }
        return bytes;
    }

    private static byte[] CompressBrotli(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var br = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            br.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    private static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}
