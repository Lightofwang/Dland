using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using IslandX.Contracts;

namespace IslandX.Core;

/// <summary>自动更新状态机。</summary>
public enum UpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Verifying,
    ReadyToRestart,
    Applying,
    TargetNotWritable,
    Error,
}

/// <summary>
/// 解析后的远端更新清单条目（或本地预览更新）。
/// </summary>
public sealed record UpdateInfo(
    string Version,
    string Tag,
    DateTimeOffset? PublishedAt,
    string ReleaseUrl,
    string NotesZh,
    string NotesEn,
    string? ExeSha256,
    long ExeSize,
    string? BrSha256,
    long BrSize,
    IReadOnlyList<string> Urls,
    bool IsPreview = false)
{
    /// <summary>按当前界面语言返回更新日志，缺失时自动回落另一种语言。</summary>
    public string GetLocalizedNotes(bool isZh)
        => isZh
            ? (!string.IsNullOrWhiteSpace(NotesZh) ? NotesZh : NotesEn)
            : (!string.IsNullOrWhiteSpace(NotesEn) ? NotesEn : NotesZh);

    /// <summary>是否具备执行一键下载、校验并自替换的全部条件。</summary>
    public bool CanDirectInstall
        => !IsPreview && UpdateService.IsValidSha256Hex(ExeSha256) && Urls.Count > 0;
}

/// <summary>
/// 暴露给 UI（设置关于页、托盘菜单、岛体更新动画）的不可变更新状态快照。
/// </summary>
public sealed record UpdateSnapshot(
    UpdateStatus Status,
    string CurrentVersion,
    UpdateInfo? AvailableUpdate,
    long BytesReceived,
    long TotalBytes,
    double? Progress,
    string? ErrorCode,
    string? ErrorDetail,
    DateTimeOffset? LastCheckedAt,
    bool IsSkipped)
{
    /// <summary>存在未被跳过的可用更新（托盘提示与启动动画以此为准）。</summary>
    public bool HasUpdate => AvailableUpdate is not null && !IsSkipped;

    /// <summary>当前是否处于检查、下载、校验或替换中。</summary>
    public bool IsBusy => Status is UpdateStatus.Checking
        or UpdateStatus.Downloading
        or UpdateStatus.Verifying
        or UpdateStatus.Applying;

    public static UpdateSnapshot CreateIdle(string currentVersion)
        => new(
            Status: UpdateStatus.Idle,
            CurrentVersion: currentVersion,
            AvailableUpdate: null,
            BytesReceived: 0,
            TotalBytes: 0,
            Progress: null,
            ErrorCode: null,
            ErrorDetail: null,
            LastCheckedAt: null,
            IsSkipped: false);
}

/// <summary>
/// 轻量 SemVer 2.0 结构体（支持 Major.Minor.Patch[-prerelease][+build]）。
/// </summary>
public readonly record struct SemVer(int Major, int Minor, int Patch, string? PreRelease = null) : IComparable<SemVer>
{
    public int CompareTo(SemVer other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        var leftHasPre = !string.IsNullOrEmpty(PreRelease);
        var rightHasPre = !string.IsNullOrEmpty(other.PreRelease);
        if (!leftHasPre && !rightHasPre) return 0;
        if (!leftHasPre) return 1;  // 正式版 > 预发布版
        if (!rightHasPre) return -1;

        var leftParts = PreRelease!.Split('.');
        var rightParts = other.PreRelease!.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < count; i++)
        {
            var lIsNum = int.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var lNum);
            var rIsNum = int.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rNum);
            if (lIsNum && rIsNum)
            {
                cmp = lNum.CompareTo(rNum);
            }
            else if (lIsNum != rIsNum)
            {
                // SemVer 2.0: 纯数字标识符优先级低于非数字标识符
                cmp = lIsNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(leftParts[i], rightParts[i]);
            }

            if (cmp != 0) return cmp;
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public override string ToString()
        => string.IsNullOrEmpty(PreRelease)
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{PreRelease}";
}

/// <summary>
/// 零依赖自动更新服务：
/// 1. 优先匿名读取 <see cref="PrimaryManifestUrl"/> 并验证配对 Ed25519 签名（<c>.sig</c>），失败按静态镜像链顺序回落；绝不降级到未签名清单或未签名 API；
/// 2. 严格限制 HTTPS 信任域名白名单与 64 位 SHA-256 校验（优先 .br Brotli 传输，自动回落原始 .exe）；
/// 3. 零脚本自替换：由已校验的新 exe 自身以 <c>--apply-update</c> 完成等待旧进程退出、备份轮转（最多 3 份）、
///    原子替换、二次哈希核对（失败自动回滚）并重拉新版本，再用 <c>--cleanup-update</c> 清理暂存文件。
/// </summary>
public sealed partial class UpdateService : IDisposable
{
    public const string PrimaryManifestUrl = "https://shima.miruku.tech/update.json";
    public const string FallbackReleaseManifestUrl = "https://github.com/Miruku-H/Shima/releases/latest/download/update.json";
    public const string FallbackRawManifestUrl = "https://raw.githubusercontent.com/Miruku-H/Shima/main/site/update.json";
    public const string FallbackGithubReleaseUrl = "https://api.github.com/repos/Miruku-H/Shima/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/Miruku-H/Shima/releases";
    internal const string PinnedManifestPublicKeyBase64 = "gVTPSxs0rZ3O7O6Sgm/Yhbt8OfxGWWbg9O/Y7Qh0kdg=";
    internal const int ManifestSignatureLength = 64;
    private static readonly byte[] PinnedManifestPublicKeyBytes = Convert.FromBase64String(PinnedManifestPublicKeyBase64);
    internal static ReadOnlyMemory<byte>? ManifestPublicKeyOverrideForTest { get; set; }
    public const string PreviewUpdateEnvVar = "ISLANDX_PREVIEW_UPDATE";
    public const string PreviewWelcomeVersionEnvVar = "ISLANDX_PREVIEW_WELCOME_VER";
    public const string UpdateTempFolderName = "ShimaUpdate";
    public const int MaxBackups = 3;
    internal static readonly TimeSpan StaleStagingMaxAge = TimeSpan.FromDays(7);
    private const long MaxFailureMarkerBytes = 64 * 1024;

    public static readonly TimeSpan AutoCheckThrottle = TimeSpan.FromHours(6);

    private const int MaxRedirects = 5;
    private const long MaxManifestBytes = 256 * 1024;
    private const long MaxDownloadBytes = 350L * 1024 * 1024;
    private const long MaxDecompressedExeBytes = 400L * 1024 * 1024;
    private const int DownloadBufferSize = 81_920;
    private const long ProgressReportMinIntervalMs = 80;
    private const long ProgressReportMinDeltaBytes = 256 * 1024;
    private const int OldProcessWaitTimeoutMs = 15_000;
    private const int FileUnlockRetryMs = 5_000;

    private static readonly HashSet<string> TrustedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "shima.miruku.tech",
    };

    private static readonly HashSet<string> TrustedReleasePageHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "shima.miruku.tech",
    };

    // 总时限涵盖各镜像、重定向、签名及响应正文。单次传输停滞时提前让其他线路接手。
    internal TimeSpan ManifestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(15);
    internal TimeSpan ManifestIdleTimeout { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan DownloadHeadersTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan DownloadIdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private readonly AppConfig _config;
    private readonly Action _requestShutdown;
    private readonly string _currentVersion;
    private readonly Func<DateTimeOffset> _clockUtc;
    private readonly HttpMessageHandler? _customHandler;
    private readonly string? _targetExeOverride;
    private readonly string? _stagingRootOverride;
    private readonly Func<string, string[], bool>? _launchHelperOverride;
    private readonly bool _isAutoStartLaunch;

    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    private HttpClient? _directManifestHttp;
    private HttpClient? _proxyManifestHttp;
    private HttpClient? _directDownloadHttp;
    private HttpClient? _proxyDownloadHttp;
    private HttpClient? _customHttp;
    private volatile bool _preferProxy;
    private volatile string? _lastManifestSourceHost;
    private CancellationTokenSource? _downloadCts;
    private UpdateSnapshot _snapshot;
    private bool _disposed;

    public UpdateService(AppConfig config, Action requestShutdown, bool isAutoStartLaunch = false)
        : this(
            config,
            requestShutdown,
            currentVersionOverride: null,
            clockUtc: null,
            customHandler: null,
            targetExeOverride: null,
            stagingRootOverride: null,
            launchHelperOverride: null,
            isAutoStartLaunch: isAutoStartLaunch)
    {
    }

    internal UpdateService(
        AppConfig config,
        Action requestShutdown,
        string? currentVersionOverride,
        Func<DateTimeOffset>? clockUtc,
        HttpMessageHandler? customHandler,
        string? targetExeOverride,
        string? stagingRootOverride,
        Func<string, string[], bool>? launchHelperOverride,
        bool isAutoStartLaunch = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(requestShutdown);

        _config = config;
        _requestShutdown = requestShutdown;
        _currentVersion = !string.IsNullOrWhiteSpace(currentVersionOverride)
            ? NormalizeVersionString(currentVersionOverride)
            : GetCurrentAppVersion();
        _clockUtc = clockUtc ?? (() => DateTimeOffset.UtcNow);
        _customHandler = customHandler;
        _targetExeOverride = targetExeOverride;
        _stagingRootOverride = stagingRootOverride;
        _launchHelperOverride = launchHelperOverride;
        _isAutoStartLaunch = isAutoStartLaunch;

        _snapshot = UpdateSnapshot.CreateIdle(_currentVersion) with
        {
            LastCheckedAt = config.LastUpdateCheckUtc,
        };
    }

    public UpdateSnapshot CurrentSnapshot
    {
        get
        {
            lock (_stateGate) return _snapshot;
        }
    }

    public event Action<UpdateSnapshot>? SnapshotChanged;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelDownload();
        _directManifestHttp?.Dispose();
        _proxyManifestHttp?.Dispose();
        _directDownloadHttp?.Dispose();
        _proxyDownloadHttp?.Dispose();
        _customHttp?.Dispose();
        _operationGate.Dispose();
    }

    // ===== 更新检查 =====

    /// <summary>
    /// 检查是否有新版本。
    /// <paramref name="force"/> 为 <c>false</c> 时遵守 6 小时节流且静默吞掉网络异常（适合启动后台检查）；
    /// <paramref name="force"/> 为 <c>true</c> 时忽略节流并将错误展示给 UI。
    /// </summary>
    public async Task<UpdateSnapshot> CheckForUpdatesAsync(bool force = false, CancellationToken ct = default)
    {
        if (_disposed) return CurrentSnapshot;

        // 预览模式（ISLANDX_PREVIEW_UPDATE）：绕过网络与节流，立即生成只读预览更新
        if (TryCreatePreviewUpdateFromEnvironment(_currentVersion) is { } preview)
        {
            var isSkipped = IsVersionSkipped(preview.Version, _config.SkippedVersion);
            return PublishSnapshot(new UpdateSnapshot(
                Status: UpdateStatus.Available,
                CurrentVersion: _currentVersion,
                AvailableUpdate: preview,
                BytesReceived: 0,
                TotalBytes: 0,
                Progress: null,
                ErrorCode: null,
                ErrorDetail: null,
                LastCheckedAt: _clockUtc(),
                IsSkipped: isSkipped));
        }

        if (!await _operationGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return CurrentSnapshot;
        }

        try
        {
            var nowUtc = _clockUtc();
            if (!force && _config.LastUpdateCheckUtc is { } lastCheck)
            {
                var elapsed = nowUtc - lastCheck;
                if (elapsed >= TimeSpan.Zero && elapsed < AutoCheckThrottle)
                {
                    Diag.Log($"[update] 跳过自动检查（距上次仅 {elapsed.TotalMinutes:F0} 分钟）");
                    return CurrentSnapshot;
                }
            }

            var prev = CurrentSnapshot;
            PublishSnapshot(prev with
            {
                Status = UpdateStatus.Checking,
                ErrorCode = null,
                ErrorDetail = null,
            });

            var (info, fetchErrorCode, fetchError) = await FetchLatestUpdateInfoAsync(ct).ConfigureAwait(false);
            if (info is null)
            {
                Diag.Log($"[update] 检查失败: {fetchErrorCode ?? "unknown"} ({fetchError})");
                if (!force)
                {
                    // 启动静默检查失败不打扰用户
                    return PublishSnapshot(prev with { Status = prev.AvailableUpdate is not null ? UpdateStatus.Available : UpdateStatus.Idle });
                }

                return PublishSnapshot(prev with
                {
                    Status = UpdateStatus.Error,
                    ErrorCode = fetchErrorCode ?? "network",
                    ErrorDetail = fetchError ?? "Failed to reach update server.",
                });
            }

            _config.LastUpdateCheckUtc = nowUtc;
            _config.RequestSave();

            if (IsNewerVersion(info.Version, _currentVersion))
            {
                var skipped = IsVersionSkipped(info.Version, _config.SkippedVersion);
                Diag.Log($"[update] 发现新版本 {info.Tag}（当前 v{_currentVersion}，skipped={skipped}）");
                return PublishSnapshot(new UpdateSnapshot(
                    Status: UpdateStatus.Available,
                    CurrentVersion: _currentVersion,
                    AvailableUpdate: info,
                    BytesReceived: 0,
                    TotalBytes: info.BrSize > 0 && IsValidSha256Hex(info.BrSha256) ? info.BrSize : info.ExeSize,
                    Progress: null,
                    ErrorCode: null,
                    ErrorDetail: null,
                    LastCheckedAt: nowUtc,
                    IsSkipped: skipped));
            }

            Diag.Log($"[update] 已是最新（当前 v{_currentVersion}，远端 {info.Tag}）");
            return PublishSnapshot(new UpdateSnapshot(
                Status: UpdateStatus.UpToDate,
                CurrentVersion: _currentVersion,
                AvailableUpdate: null,
                BytesReceived: 0,
                TotalBytes: 0,
                Progress: null,
                ErrorCode: null,
                ErrorDetail: null,
                LastCheckedAt: nowUtc,
                IsSkipped: false));
        }
        catch (OperationCanceledException)
        {
            var snap = CurrentSnapshot;
            return PublishSnapshot(snap with
            {
                Status = snap.AvailableUpdate is not null ? UpdateStatus.Available : UpdateStatus.Idle,
            });
        }
        finally
        {
            if (!_disposed)
            {
                try { _operationGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    // ===== 下载、校验并应用 =====

    public async Task<UpdateSnapshot> DownloadAndApplyUpdateAsync(CancellationToken ct = default)
    {
        if (_disposed) return CurrentSnapshot;

        var snap = CurrentSnapshot;
        if (snap.AvailableUpdate is null)
        {
            snap = await CheckForUpdatesAsync(force: true, ct).ConfigureAwait(false);
            if (snap.AvailableUpdate is null) return snap;
        }

        var info = snap.AvailableUpdate;
        if (info.IsPreview)
        {
            return PublishSnapshot(snap with
            {
                Status = UpdateStatus.Error,
                ErrorCode = "preview_only",
                ErrorDetail = "Preview mode cannot overwrite the executable.",
            });
        }

        if (!IsValidSha256Hex(info.ExeSha256))
        {
            return PublishSnapshot(snap with
            {
                Status = UpdateStatus.Error,
                ErrorCode = "hash_missing",
                ErrorDetail = "Release manifest is missing a valid SHA-256 digest.",
            });
        }

        var targetExePath = ResolveTargetExePath();
        if (string.IsNullOrWhiteSpace(targetExePath)
            || IsDotnetHostExe(targetExePath)
            || !IsTargetDirectoryWritable(targetExePath))
        {
            Diag.Log($"[update] 目标目录不可写或非独立 exe，引导手动下载");
            return PublishSnapshot(snap with
            {
                Status = UpdateStatus.TargetNotWritable,
                ErrorCode = "target_not_writable",
                ErrorDetail = "Application folder is read-only.",
            });
        }

        if (!await _operationGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return CurrentSnapshot;
        }

        CancellationTokenSource? linkedCts = null;
        string? stagedExePath = null;
        try
        {
            var dlCts = new CancellationTokenSource();
            lock (_stateGate)
            {
                _downloadCts?.Dispose();
                _downloadCts = dlCts;
            }
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, dlCts.Token);
            var token = linkedCts.Token;

            var stagingRoot = GetStagingRoot();
            Directory.CreateDirectory(stagingRoot);

            var candidates = SelectDownloadCandidates(
                info,
                preferDomesticMirror: ShouldPreferDomesticMirror(
                    _lastManifestSourceHost,
                    _preferProxy,
                    IsChinaEnvironment()),
                synthesizeDomesticMirror: _customHandler is null);
            if (candidates.Count == 0)
            {
                return PublishSnapshot(snap with
                {
                    Status = UpdateStatus.Error,
                    ErrorCode = "untrusted_url",
                    ErrorDetail = "No trusted HTTPS download URL is available.",
                });
            }

            string? lastErrorCode = null;
            string? lastErrorDetail = null;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(DownloadTimeout);
            foreach (var (url, isBrotli) in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested)
                {
                    lastErrorCode = "network";
                    lastErrorDetail = "Update download timed out.";
                    break;
                }

                var expectedDownloadSize = isBrotli ? info.BrSize : info.ExeSize;
                PublishSnapshot(snap with
                {
                    Status = UpdateStatus.Downloading,
                    BytesReceived = 0,
                    TotalBytes = expectedDownloadSize,
                    Progress = expectedDownloadSize > 0 ? 0.0 : null,
                    ErrorCode = null,
                    ErrorDetail = null,
                    IsSkipped = false,
                });

                var stageId = $"{SanitizeVersionToken(info.Version)}-{Guid.NewGuid():N}";
                var downloadPath = Path.Combine(stagingRoot, isBrotli ? $"Shima-{stageId}.exe.br" : $"Shima-{stageId}.exe");
                var candidateExePath = isBrotli ? Path.Combine(stagingRoot, $"Shima-{stageId}.exe") : downloadPath;

                try
                {
                    var (dlOk, dlSha256, dlErrCode, dlErrDetail) = await DownloadFileToDiskAsync(
                        url,
                        downloadPath,
                        expectedDownloadSize,
                        (received, total) =>
                        {
                            var progress = total > 0 ? Math.Clamp((double)received / total, 0.0, 1.0) : (double?)null;
                            PublishSnapshot(CurrentSnapshot with
                            {
                                Status = UpdateStatus.Downloading,
                                BytesReceived = received,
                                TotalBytes = total,
                                Progress = progress,
                            });
                        },
                        deadline.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    if (!dlOk || dlSha256 is null)
                    {
                        TryDeleteFileQuietly(downloadPath);
                        lastErrorCode = dlErrCode ?? "network";
                        lastErrorDetail = dlErrDetail;
                        continue;
                    }

                    PublishSnapshot(CurrentSnapshot with
                    {
                        Status = UpdateStatus.Verifying,
                        Progress = 1.0,
                    });

                    if (isBrotli)
                    {
                        var (verifyOk, vErrCode, vErrDetail) = VerifyAndDecompressBrotliToExe(
                            downloadPath,
                            info.BrSha256!,
                            info.ExeSha256!,
                            candidateExePath,
                            precomputedBrSha256: dlSha256);

                        TryDeleteFileQuietly(downloadPath);
                        if (!verifyOk)
                        {
                            TryDeleteFileQuietly(candidateExePath);
                            lastErrorCode = vErrCode ?? "hash_mismatch";
                            lastErrorDetail = vErrDetail;
                            continue;
                        }
                    }
                    else
                    {
                        if (!string.Equals(dlSha256, info.ExeSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDeleteFileQuietly(downloadPath);
                            lastErrorCode = "hash_mismatch";
                            lastErrorDetail = "Downloaded executable SHA-256 mismatch.";
                            continue;
                        }

                        if (!IsExecutableForRid(downloadPath, CurrentArtifactRid))
                        {
                            TryDeleteFileQuietly(downloadPath);
                            lastErrorCode = "invalid_executable";
                            lastErrorDetail = "Downloaded file is not a valid Windows executable.";
                            continue;
                        }
                    }

                    stagedExePath = candidateExePath;
                    break;
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFileQuietly(downloadPath);
                    if (!string.Equals(candidateExePath, downloadPath, StringComparison.OrdinalIgnoreCase))
                        TryDeleteFileQuietly(candidateExePath);
                    if (token.IsCancellationRequested) throw;
                    lastErrorCode = "network";
                    lastErrorDetail = "Update download timed out.";
                    break;
                }
                catch (Exception ex)
                {
                    TryDeleteFileQuietly(downloadPath);
                    if (!string.Equals(candidateExePath, downloadPath, StringComparison.OrdinalIgnoreCase))
                        TryDeleteFileQuietly(candidateExePath);
                    lastErrorCode = "network";
                    lastErrorDetail = ex.GetType().Name;
                }
            }

            token.ThrowIfCancellationRequested();
            if (stagedExePath is null)
            {
                return PublishSnapshot(snap with
                {
                    Status = UpdateStatus.Error,
                    BytesReceived = 0,
                    Progress = null,
                    ErrorCode = lastErrorCode ?? "network",
                    ErrorDetail = lastErrorDetail ?? "Download failed.",
                });
            }

            PublishSnapshot(CurrentSnapshot with
            {
                Status = UpdateStatus.ReadyToRestart,
                Progress = 1.0,
                ErrorCode = null,
                ErrorDetail = null,
            });

            var helperArgs = BuildApplyHelperArgs(
                Environment.ProcessId,
                targetExePath,
                info.ExeSha256!,
                _isAutoStartLaunch,
                _currentVersion);

            PublishSnapshot(CurrentSnapshot with { Status = UpdateStatus.Applying });

            var launched = _launchHelperOverride is not null
                ? _launchHelperOverride(stagedExePath, helperArgs)
                : LaunchProcessWithArgs(stagedExePath, helperArgs);

            if (!launched)
            {
                TryDeleteFileQuietly(stagedExePath);
                return PublishSnapshot(snap with
                {
                    Status = UpdateStatus.Error,
                    ErrorCode = "apply_failed",
                    ErrorDetail = "Failed to start updater helper process.",
                });
            }

            Diag.Log($"[update] 已启动自替换进程（v{info.Version}），正在退出当前实例");
            _requestShutdown();
            return CurrentSnapshot;
        }
        catch (OperationCanceledException)
        {
            if (stagedExePath is not null) TryDeleteFileQuietly(stagedExePath);
            return PublishSnapshot(snap with
            {
                Status = UpdateStatus.Available,
                BytesReceived = 0,
                Progress = null,
                ErrorCode = null,
                ErrorDetail = null,
            });
        }
        finally
        {
            linkedCts?.Dispose();
            lock (_stateGate)
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
            }
            if (!_disposed)
            {
                try { _operationGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public void CancelDownload()
    {
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            cts = _downloadCts;
        }
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void SkipCurrentUpdate()
    {
        UpdateSnapshot updated;
        lock (_stateGate)
        {
            if (_snapshot.AvailableUpdate is not { } info) return;
            _config.SkippedVersion = info.Version;
            updated = _snapshot with { IsSkipped = true };
            _snapshot = updated;
        }

        _config.Save();
        SnapshotChanged?.Invoke(updated);
    }

    public void ClearSkippedVersion()
    {
        UpdateSnapshot? updated = null;
        lock (_stateGate)
        {
            if (string.IsNullOrWhiteSpace(_config.SkippedVersion) && !_snapshot.IsSkipped) return;
            _config.SkippedVersion = null;
            if (_snapshot.IsSkipped)
            {
                updated = _snapshot with { IsSkipped = false };
                _snapshot = updated;
            }
        }

        _config.Save();
        if (updated is not null) SnapshotChanged?.Invoke(updated);
    }

    public void OpenReleasePage()
    {
        var rawUrl = CurrentSnapshot.AvailableUpdate?.ReleaseUrl;
        var target = IsTrustedReleasePageUrl(rawUrl) ? rawUrl! : ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch
        {
            // 浏览器无法唤起时静默忽略
        }
    }

    // ===== 零脚本自替换 CLI 入口（在 App.OnStartup 最早阶段调用） =====

    /// <summary>
    /// 处理更新自替换相关命令行参数。
    /// <list type="bullet">
    /// <item><c>--apply-update &lt;oldPid&gt; &lt;targetExe&gt; [--autostart] [--expected-sha256 &lt;hex&gt;]</c>：
    /// 等待旧进程退出、备份并原子替换目标 exe、校验 SHA-256（失败自动回滚）、重拉新版，返回 <c>true</c> 表示本进程应立即退出。</item>
    /// <item><c>--cleanup-update &lt;stagedExe&gt;</c>：
    /// 仅当路径严格位于 <c>%TEMP%\ShimaUpdate\</c> 内时后台重试删除暂存文件，返回 <c>false</c> 继续正常启动。</item>
    /// </list>
    /// </summary>
    public static bool TryHandleUpdateCliArgs(string[]? args, out int exitCode)
    {
        exitCode = 0;
        if (args is null || args.Length == 0) return false;

        // 1. --apply-update
        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--apply-update", StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 2 >= args.Length
                || !int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var oldPid)
                || oldPid <= 0)
            {
                Diag.Log("[update-apply] 参数无效：缺少 oldPid 或 targetExe");
                exitCode = 2;
                return true;
            }

            var targetExe = args[i + 2];
            var preserveAutoStart = false;
            string? expectedSha256 = null;
            string? fromVersion = null;

            for (var j = i + 3; j < args.Length; j++)
            {
                if (string.Equals(args[j], "--autostart", StringComparison.OrdinalIgnoreCase))
                {
                    preserveAutoStart = true;
                }
                else if (string.Equals(args[j], "--expected-sha256", StringComparison.OrdinalIgnoreCase)
                         && j + 1 < args.Length)
                {
                    expectedSha256 = args[++j];
                }
                else if (string.Equals(args[j], "--from-version", StringComparison.OrdinalIgnoreCase)
                         && j + 1 < args.Length)
                {
                    fromVersion = args[++j];
                }
            }

            var stagedExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(stagedExe) || !File.Exists(stagedExe))
            {
                Diag.Log("[update-apply] 无法定位当前暂存 exe 路径");
                exitCode = 3;
                return true;
            }

            var (ok, _, err) = ApplyUpdateCore(
                stagedExePath: stagedExe,
                targetExePath: targetExe,
                expectedSha256: expectedSha256,
                oldPid: oldPid,
                preserveAutoStart: preserveAutoStart,
                maxBackups: MaxBackups,
                fromVersion: fromVersion);

            if (!ok)
            {
                Diag.Log($"[update-apply] 自替换失败: {err}");
                exitCode = 1;
            }
            return true;
        }

        // 新助手等待就绪时暂存 exe 仍在使用，确认后再开始清理重试。旧助手沿用原时机。
        if (!args.Contains(StartupReadyArg)) QueueUpdateCleanup(args);
        return false;
    }

    private static void QueueUpdateCleanup(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--cleanup-update", StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 1 < args.Length)
            {
                var stagedPath = args[i + 1];
                if (IsPathInsideUpdateTempDir(stagedPath))
                {
                    _ = Task.Run(() => CleanupStagedFileWithRetry(stagedPath));
                }
                else
                {
                    Diag.Log("[update-cleanup] 拒绝清理非暂存目录路径");
                }
            }

            return;
        }
    }

    /// <summary>检测本次启动是否由自动更新刚替换重启（<c>--just-updated [fromVer]</c>）。</summary>
    public static bool TryGetJustUpdatedFromVersion(string[]? args, out string? fromVersion)
    {
        fromVersion = null;
        if (args is null || args.Length == 0) return false;

        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--just-updated", StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                fromVersion = args[i + 1].Trim();
            return true;
        }

        return false;
    }

    internal static (bool Success, string? BackupPath, string? Error) ApplyUpdateCore(
        string stagedExePath,
        string targetExePath,
        string? expectedSha256,
        int? oldPid,
        bool preserveAutoStart = false,
        int maxBackups = MaxBackups,
        Func<string, string>? hashTargetOverrideForTest = null,
        Func<string, string[], bool>? launchCallbackOverride = null,
        string? fromVersion = null,
        Action<string, string>? replaceTargetOverrideForTest = null,
        string? failureMarkerPathOverride = null,
        StartupProbe? startupProbeOverrideForTest = null)
    {
        if (string.IsNullOrWhiteSpace(stagedExePath) || !File.Exists(stagedExePath))
            return (false, null, "staged_missing");

        if (string.IsNullOrWhiteSpace(targetExePath)
            || !targetExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, "invalid_target");
        }

        var fullStaged = Path.GetFullPath(stagedExePath);
        var fullTarget = Path.GetFullPath(targetExePath);
        if (string.Equals(fullStaged, fullTarget, StringComparison.OrdinalIgnoreCase))
            return (false, null, "same_path");

        if (IsDotnetHostExe(fullTarget))
            return (false, null, "refused_dotnet_host");

        string stagedHash;
        try
        {
            stagedHash = ComputeFileSha256(fullStaged);
        }
        catch (Exception ex)
        {
            return (false, null, $"staged_hash_failed:{ex.GetType().Name}");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            if (!TryNormalizeSha256(expectedSha256, out var normalizedExpected)
                || !string.Equals(stagedHash, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, "staged_hash_mismatch");
            }
            expectedSha256 = normalizedExpected;
        }
        else
        {
            expectedSha256 = stagedHash;
        }

        if (oldPid is { } pid && pid > 0 && pid != Environment.ProcessId)
        {
            WaitForProcessExitBestEffort(pid, OldProcessWaitTimeoutMs);
        }

        var targetDir = Path.GetDirectoryName(fullTarget);
        if (string.IsNullOrWhiteSpace(targetDir))
            return (false, null, "invalid_target_dir");

        Directory.CreateDirectory(targetDir);

        string? backupPath = null;
        string? sameDirTmp = null;
        var targetTouched = false;

        try
        {
            // 1. 备份当前目标 exe（带文件解锁短暂重试）
            if (File.Exists(fullTarget))
            {
                WaitForFileWritableBestEffort(fullTarget, FileUnlockRetryMs);
                backupPath = BuildUniqueBackupPath(fullTarget);
                CopyFileWithRetry(fullTarget, backupPath, FileUnlockRetryMs);
            }

            // 2. 将已校验的暂存 exe 拷贝到目标同目录临时文件并刷盘，确保同卷原子替换
            sameDirTmp = $"{fullTarget}.{Guid.NewGuid():N}.updating";
            CopyFileWriteThrough(fullStaged, sameDirTmp);

            // 3. 原子替换目标 exe
            targetTouched = true;
            if (replaceTargetOverrideForTest is not null)
                replaceTargetOverrideForTest(sameDirTmp, fullTarget);
            else
                ReplaceTargetFileWithRetry(sameDirTmp, fullTarget, FileUnlockRetryMs);
            sameDirTmp = null; // 已被移走

            // 4. 二次校验目标 exe SHA-256；失败则从备份自动回滚并重拉旧版，避免用户桌面上应用彻底消失
            var verifiedHash = hashTargetOverrideForTest is not null
                ? hashTargetOverrideForTest(fullTarget)
                : ComputeFileSha256(fullTarget);

            if (!string.Equals(verifiedHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                const string errorCode = "target_hash_mismatch_rolled_back";
                var rolledBack = RollbackFromBackup(backupPath, fullTarget);
                Diag.Log($"[update-apply] 替换后二次哈希校验失败 ({errorCode})，回滚旧版{(rolledBack ? "成功" : "失败")}: expected={expectedSha256}, actual={verifiedHash}");
                RecordUpdateFailure(
                    errorCode,
                    detail: rolledBack
                        ? $"Target SHA-256 verification failed after replacement (expected {expectedSha256}, got {verifiedHash ?? "null"}); rolled back to previous version."
                        : $"Target SHA-256 verification failed after replacement (expected {expectedSha256}, got {verifiedHash ?? "null"}); rollback to previous version failed.",
                    markerPathOverride: failureMarkerPathOverride);

                if (rolledBack)
                {
                    // 旧进程已退出，回滚完成后尝试重拉已恢复的旧版 exe，防止用户陷入无运行实例状态
                    string[] rollbackArgs = preserveAutoStart ? ["--autostart"] : [];
                    var rollbackLaunched = TryFallbackRelaunch(fullTarget, rollbackArgs, launchCallbackOverride);
                    Diag.Log($"[update-apply] {errorCode} 回滚后重拉旧版目标 exe: {(rollbackLaunched ? "成功" : "失败")} ({fullTarget})");
                }

                return (false, backupPath, errorCode);
            }

            // 5. 重拉新版 exe 并传入 --cleanup-update 与 --just-updated
            var relaunchArgs = new List<string>(5) { "--cleanup-update", fullStaged, "--just-updated" };
            if (!string.IsNullOrWhiteSpace(fromVersion))
                relaunchArgs.Add(SanitizeVersionToken(fromVersion));
            if (preserveAutoStart) relaunchArgs.Add("--autostart");

            // 自此以后只能根据启动结果明确回滚。不能让轮转备份等异常覆盖仍在运行的程序。
            targetTouched = false;
            var startup = LaunchAndWaitForStartup(fullTarget, [.. relaunchArgs], fallback: false,
                launchCallbackOverride, startupProbeOverrideForTest);
            string[] fallbackArgs = preserveAutoStart ? ["--autostart"] : [];
            if (startup == StartupResult.LaunchFailed)
            {
                // 保持原来的兜底行为和故障提示，但精简参数启动的新版也必须确认就绪。
                RecordUpdateFailure("relaunch_failed", "Primary relaunch after update replacement failed.", failureMarkerPathOverride);
                startup = LaunchAndWaitForStartup(fullTarget, fallbackArgs, fallback: true,
                    launchCallbackOverride, startupProbeOverrideForTest);
                if (startup == StartupResult.Ready)
                    return (false, backupPath, "relaunch_failed");
            }

            if (startup != StartupResult.Ready)
            {
                if (startup is StartupResult.StillRunning or StartupResult.Unknown)
                {
                    const string unconfirmed = "startup_unconfirmed";
                    RecordUpdateFailure(unconfirmed,
                        "Cannot confirm that the new instance exited. The backup has been kept and the executable was left unchanged.",
                        failureMarkerPathOverride);
                    Diag.Log($"[update-apply] 无法确认新版已退出，保留备份并跳过回滚 ({startup})");
                    return (false, backupPath, unconfirmed);
                }

                var rolledBack = RollbackFromBackup(backupPath, fullTarget);
                var (code, reason) = startup switch
                {
                    StartupResult.Exited => ("startup_exited", "Updated app exited before completing startup."),
                    StartupResult.TimedOut => ("startup_timeout", "Updated app did not finish starting in time and was stopped."),
                    _ => ("relaunch_failed", "Primary and fallback relaunch of updated executable failed."),
                };
                if (rolledBack && startup != StartupResult.LaunchFailed) code += "_rolled_back";
                var detail = rolledBack
                    ? $"{reason} Automatically rolled back to previous version."
                    : $"{reason} Could not restore the previous version.";
                RecordUpdateFailure(code, detail, failureMarkerPathOverride);
                Diag.Log($"[update-apply] {code} {detail}");
                if (rolledBack)
                {
                    // 旧版无需支持启动确认协议。重拉前先持久化失败原因，供旧版启动后读取。
                    var rollbackLaunched = TryFallbackRelaunch(fullTarget, fallbackArgs, launchCallbackOverride);
                    Diag.Log($"[update-apply] {code} 回滚后重拉旧版目标 exe: {(rollbackLaunched ? "成功" : "失败")} ({fullTarget})");
                }
                return (false, backupPath, code);
            }

            // 6. 新版成功启动后再轮转旧备份（最多保留 maxBackups 份），避免失败回滚前过早删除可用旧版
            try { PruneBackups(fullTarget, maxBackups); }
            catch (Exception ex) { Diag.Log($"[update-apply] 轮转备份失败: {ex.GetType().Name}"); }
            ClearUpdateFailureNotice(failureMarkerPathOverride);
            return (true, backupPath, null);
        }
        catch (Exception ex)
        {
            if (sameDirTmp is not null) TryDeleteFileQuietly(sameDirTmp);
            if (targetTouched && backupPath is not null)
            {
                var rolledBack = RollbackFromBackup(backupPath, fullTarget);
                var errorCode = $"replace_failed_rolled_back:{ex.GetType().Name}";
                Diag.Log($"[update-apply] 替换目标 exe 异常并回滚旧版{(rolledBack ? "成功" : "失败")} ({errorCode}): {ex.Message}");
                RecordUpdateFailure(
                    errorCode,
                    detail: rolledBack
                        ? $"{ex.GetType().Name}: {ex.Message}"
                        : $"{ex.GetType().Name}: {ex.Message}; rollback failed.",
                    markerPathOverride: failureMarkerPathOverride);

                // 回滚完成后重新拉起已恢复的旧版 exe，避免更新失败后应用彻底消失
                if (rolledBack)
                {
                    string[] rollbackArgs = preserveAutoStart ? ["--autostart"] : [];
                    var rollbackLaunched = TryFallbackRelaunch(fullTarget, rollbackArgs, launchCallbackOverride);
                    Diag.Log($"[update-apply] 回滚后重拉旧版目标 exe: {(rollbackLaunched ? "成功" : "失败")} ({fullTarget})");
                }
                return (false, backupPath, errorCode);
            }
            Diag.Log($"[update-apply] 更新应用失败 (apply_failed:{ex.GetType().Name}): {ex.Message}");
            return (false, backupPath, $"apply_failed:{ex.GetType().Name}");
        }
    }

    internal static IReadOnlyList<string> PruneBackups(string targetExePath, int maxBackups = MaxBackups)
    {
        var removed = new List<string>();
        if (string.IsNullOrWhiteSpace(targetExePath) || maxBackups < 0) return removed;

        var fullTarget = Path.GetFullPath(targetExePath);
        var dir = Path.GetDirectoryName(fullTarget);
        var exeName = Path.GetFileName(fullTarget);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(exeName) || !Directory.Exists(dir))
            return removed;

        var backupPattern = new Regex(
            "^" + Regex.Escape(exeName) + @"\.backup-(\d{8}-\d{6})(?:-(\d+))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var candidates = new List<(FileInfo File, DateTime SortKey)>();
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles())
        {
            var m = backupPattern.Match(file.Name);
            if (!m.Success) continue;

            var sortKey = file.LastWriteTimeUtc;
            if (DateTime.TryParseExact(
                    m.Groups[1].Value,
                    "yyyyMMdd-HHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var parsed))
            {
                if (m.Groups[2].Success && long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var suffixNum))
                    parsed = parsed.AddTicks(suffixNum);
                sortKey = parsed.ToUniversalTime();
            }

            candidates.Add((file, sortKey));
        }

        candidates.Sort((a, b) =>
        {
            var cmp = b.SortKey.CompareTo(a.SortKey);
            if (cmp != 0) return cmp;
            cmp = b.File.LastWriteTimeUtc.CompareTo(a.File.LastWriteTimeUtc);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(b.File.Name, a.File.Name);
        });

        for (var i = maxBackups; i < candidates.Count; i++)
        {
            try
            {
                candidates[i].File.Delete();
                removed.Add(candidates[i].File.Name);
            }
            catch
            {
                // 旧备份偶尔被占用时跳过，不阻塞更新成功
            }
        }

        return removed;
    }

    internal static bool IsPathInsideUpdateTempDir(string? candidatePath, string? allowedTempRoot = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;

        try
        {
            var root = Path.GetFullPath(allowedTempRoot ?? GetDefaultStagingRoot())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            var full = Path.GetFullPath(candidatePath);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return false;

            // 拒绝根目录本身或带子目录穿越
            if (full.Length <= root.Length)
                return false;

            if (Directory.Exists(full))
                return false;

            if (File.Exists(full))
            {
                var attrs = File.GetAttributes(full);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryCleanupStagedFile(string? stagedPath, string? allowedTempRoot = null)
    {
        if (!IsPathInsideUpdateTempDir(stagedPath, allowedTempRoot))
            return false;

        try
        {
            if (!File.Exists(stagedPath!)) return true;
            File.Delete(stagedPath!);
            return !File.Exists(stagedPath!);
        }
        catch
        {
            return false;
        }
    }

    private static void CleanupStagedFileWithRetry(string stagedPath)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (TryCleanupStagedFile(stagedPath))
                return;
            Thread.Sleep(250);
        }
    }

    /// <summary>
    /// 清扫更新暂存目录（默认 %TEMP%\ShimaUpdate）中超过 7 天且不属于当前进程的遗留文件。
    /// 仅删除顶层普通文件，严格复用 <see cref="IsPathInsideUpdateTempDir"/> 防止目录穿越与重解析点跟随。
    /// </summary>
    internal static int SweepStaleStagingFiles(
        string? stagingRootOverride = null,
        TimeSpan? maxAgeOverride = null,
        DateTime? utcNowOverride = null,
        string? currentProcessPathOverride = null)
    {
        var deleted = 0;
        try
        {
            var root = Path.GetFullPath(stagingRootOverride ?? GetDefaultStagingRoot());
            if (!Directory.Exists(root))
                return 0;

            // 若暂存根目录自身是重解析点，直接跳过以防止路径被重定向到外部目录
            if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            {
                Diag.Log($"[update-cleanup] 暂存根目录为重解析点，跳过清扫: {root}");
                return 0;
            }

            var maxAge = maxAgeOverride ?? StaleStagingMaxAge;
            if (maxAge < TimeSpan.Zero) maxAge = TimeSpan.Zero;

            var nowUtc = utcNowOverride ?? DateTime.UtcNow;
            var cutoffUtc = nowUtc - maxAge;

            var rawProcPath = currentProcessPathOverride ?? Environment.ProcessPath;
            string? fullProcPath = null;
            if (!string.IsNullOrWhiteSpace(rawProcPath))
            {
                try { fullProcPath = Path.GetFullPath(rawProcPath); }
                catch { fullProcPath = null; }
            }

            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = 0, // 不默认跳过隐藏/系统文件，由安全校验统一裁决
                IgnoreInaccessible = true,
            };

            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", enumOpts))
            {
                try
                {
                    var fullFile = Path.GetFullPath(file.FullName);

                    // 绝不触碰当前进程对应的可执行文件
                    if (fullProcPath is not null
                        && string.Equals(fullFile, fullProcPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // 必须严格位于暂存根目录内且非目录、非重解析点
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        || !IsPathInsideUpdateTempDir(fullFile, root))
                    {
                        continue;
                    }

                    // 严格以 LastWriteTimeUtc 判断是否超过留存阈值（> 7 天）
                    if (file.LastWriteTimeUtc >= cutoffUtc)
                        continue;

                    if (TryCleanupStagedFile(fullFile, root))
                        deleted++;
                }
                catch
                {
                    // 单个暂存文件正被占用或无权限时静默跳过，不阻塞其余清理
                }
            }

            if (deleted > 0)
                Diag.Log($"[update-cleanup] 已清扫 {deleted} 个超过 {maxAge.TotalDays:F0} 天的过期更新暂存文件");
        }
        catch (Exception ex)
        {
            Diag.Log($"[update-cleanup] 清扫过期更新暂存文件异常: {ex.GetType().Name}");
        }

        return deleted;
    }

    internal static string GetDefaultUpdateFailureMarkerPath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "IslandX",
            "update-failure.json");

    internal static string ResolveUpdateFailureMarkerPath(string? markerPathOverride = null)
        => !string.IsNullOrWhiteSpace(markerPathOverride)
            ? markerPathOverride
            : GetDefaultUpdateFailureMarkerPath();

    private static bool IsBlockedDefaultFailureMarkerPath(string resolvedFullPath)
    {
        if (!AppConfig.BlockDefaultPathWritesForTests) return false;

        try
        {
            var defaultFull = Path.GetFullPath(GetDefaultUpdateFailureMarkerPath());
            return string.Equals(resolvedFullPath, defaultFull, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static void RecordUpdateFailure(
        string errorCode,
        string? detail = null,
        string? markerPathOverride = null,
        DateTimeOffset? occurredAtUtcOverride = null)
    {
        if (string.IsNullOrWhiteSpace(errorCode)) return;

        try
        {
            var path = Path.GetFullPath(ResolveUpdateFailureMarkerPath(markerPathOverride));
            if (IsBlockedDefaultFailureMarkerPath(path))
                return;

            if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                Diag.Log($"[update-apply] 故障标记路径为重解析点，拒绝写入: {path}");
                return;
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var notice = new UpdateFailureNotice(
                errorCode.Trim(),
                string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                occurredAtUtcOverride ?? DateTimeOffset.UtcNow);

            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                var json = JsonSerializer.Serialize(notice);
                File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                TryDeleteFileQuietly(tmp);
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[update-apply] 写入更新故障标记失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static UpdateFailureNotice? ConsumeUpdateFailureNotice(string? markerPathOverride = null)
    {
        try
        {
            var path = Path.GetFullPath(ResolveUpdateFailureMarkerPath(markerPathOverride));
            if (IsBlockedDefaultFailureMarkerPath(path) || !File.Exists(path)) return null;

            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                Diag.Log($"[update] 更新故障标记路径为重解析点，跳过读取: {path}");
                return null;
            }

            UpdateFailureNotice? parsed = null;
            try
            {
                var info = new FileInfo(path);
                if (info.Length is > 0 and <= MaxFailureMarkerBytes)
                {
                    var json = File.ReadAllText(path, Encoding.UTF8);
                    parsed = JsonSerializer.Deserialize<UpdateFailureNotice>(json);
                }
            }
            finally
            {
                // 无论解析是否成功均一次性消费并删除标记，避免损坏标记每次启动反复提示
                TryDeleteFileQuietly(path);
            }

            return parsed is not null && !string.IsNullOrWhiteSpace(parsed.ErrorCode)
                ? parsed
                : null;
        }
        catch (Exception ex)
        {
            Diag.Log($"[update] 读取更新故障标记失败: {ex.GetType().Name}");
            return null;
        }
    }

    internal static void ClearUpdateFailureNotice(string? markerPathOverride = null)
    {
        try
        {
            var path = Path.GetFullPath(ResolveUpdateFailureMarkerPath(markerPathOverride));
            if (IsBlockedDefaultFailureMarkerPath(path) || !File.Exists(path)) return;
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
            TryDeleteFileQuietly(path);
        }
        catch
        {
        }
    }

    internal void ApplyStartupFailureNotice(UpdateFailureNotice notice)
    {
        if (_disposed || notice is null) return;
        var prev = CurrentSnapshot;
        PublishSnapshot(prev with
        {
            Status = UpdateStatus.Error,
            ErrorCode = notice.ErrorCode,
            ErrorDetail = Loc.App.UpdateFailureSummary(notice.ErrorCode, notice.Detail),
        });
    }

    internal static IslandActivity BuildUpdateFailureActivity(UpdateFailureNotice notice)
    {
        string title;
        string subtitle;

        if (notice.ErrorCode.StartsWith("relaunch_failed", StringComparison.OrdinalIgnoreCase))
        {
            title = Loc.App.UpdateRelaunchFailedTitle;
            subtitle = Loc.App.UpdateRelaunchFailedSubtitle(notice.ErrorCode);
        }
        else if (notice.ErrorCode.StartsWith("replace_failed_rolled_back", StringComparison.OrdinalIgnoreCase)
                 || notice.ErrorCode.Equals("target_hash_mismatch_rolled_back", StringComparison.OrdinalIgnoreCase)
                 || notice.ErrorCode is "startup_exited_rolled_back" or "startup_timeout_rolled_back")
        {
            title = Loc.App.UpdateRolledBackTitle;
            subtitle = Loc.App.UpdateRolledBackSubtitle(notice.ErrorCode);
        }
        else
        {
            title = Loc.App.UpdateGenericFailedTitle;
            subtitle = Loc.App.UpdateGenericFailedSubtitle(notice.ErrorCode);
        }

        return new IslandActivity
        {
            Id = $"update-failure:{notice.ErrorCode}",
            ProviderId = UpdateFailureNoticeProvider.ProviderKey,
            Priority = ActivityPriority.High,
            Glyph = "\uE7BA",
            Title = title,
            Subtitle = subtitle,
            AccentColor = Color.FromRgb(0xFF, 0x45, 0x3A),
            AutoDismissAfter = TimeSpan.FromSeconds(8),
            WantsMainSlot = true,
        };
    }

    internal static bool IsTargetDirectoryWritable(string? targetExePath)
    {
        if (string.IsNullOrWhiteSpace(targetExePath)) return false;

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(targetExePath));
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;

            var probePath = Path.Combine(dir, $".shima-write-probe-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0);
            }
            File.Delete(probePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ===== 静态解析、校验与版本比较 =====

    public static string GetCurrentAppVersion()
    {
        var asm = typeof(UpdateService).Assembly;

        string? infoVer = null;
        try
        {
            infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        }
        catch
        {
            // 反射自定义特性失败时继续尝试从程序集版本号推导
        }

        Version? asmVer = null;
        try
        {
            asmVer = asm.GetName().Version;
        }
        catch
        {
            // 无法获取程序集版本号时由 ResolveAppVersion 提供中性兜底
        }

        return ResolveAppVersion(infoVer, asmVer);
    }

    /// <summary>
    /// 解析当前应用版本号：优先使用 <see cref="AssemblyInformationalVersionAttribute"/>，
    /// 缺失或无法解析时从程序集版本推导，绝不硬编码任何历史发布版本号。
    /// </summary>
    internal static string ResolveAppVersion(string? infoVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var plusIdx = infoVersion.IndexOf('+');
            var cleaned = plusIdx >= 0 ? infoVersion[..plusIdx] : infoVersion;
            if (TryParseSemVer(cleaned, out var parsed))
                return parsed.ToString();
        }

        if (assemblyVersion is not null)
            return $"{Math.Max(0, assemblyVersion.Major)}.{Math.Max(0, assemblyVersion.Minor)}.{Math.Max(0, assemblyVersion.Build)}";

        // 仅当调用方传入 null 且程序集版本信息均不可用时返回中性零版本，避免写死历史发布号
        return "0.0.0";
    }

    public static bool TryParseSemVer(string? text, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        // 剥离 build metadata (+...)
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        string? pre = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = s[(dashIdx + 1)..];
            if (string.IsNullOrWhiteSpace(pre)) return false;
            foreach (var part in pre.Split('.'))
            {
                if (string.IsNullOrEmpty(part)) return false;
                foreach (var ch in part)
                {
                    if (!char.IsAsciiLetterOrDigit(ch) && ch != '-') return false;
                }
            }
            s = s[..dashIdx];
        }

        var nums = s.Split('.');
        if (nums.Length is < 2 or > 4) return false;

        if (!int.TryParse(nums[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return false;
        if (!int.TryParse(nums[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)) return false;

        var patch = 0;
        if (nums.Length >= 3 && !int.TryParse(nums[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
            return false;
        if (nums.Length == 4 && !int.TryParse(nums[3], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return false;

        version = new SemVer(major, minor, patch, pre);
        return true;
    }

    public static int CompareVersions(string left, string right)
    {
        if (!TryParseSemVer(left, out var lv) || !TryParseSemVer(right, out var rv))
            return string.Compare(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

        return lv.CompareTo(rv);
    }

    public static bool IsNewerVersion(string? candidate, string? current)
        => TryParseSemVer(candidate, out var candVer)
           && TryParseSemVer(current, out var currVer)
           && candVer.CompareTo(currVer) > 0;

    public static bool IsTrustedDownloadUrl(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && IsTrustedDownloadUrl(uri);

    public static bool IsTrustedDownloadUrl(Uri? uri)
        => uri is not null
           && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && uri.IsDefaultPort
           && string.IsNullOrEmpty(uri.UserInfo)
           && TrustedDownloadHosts.Contains(uri.Host);

    public static bool IsTrustedReleasePageUrl(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && uri.IsDefaultPort
           && string.IsNullOrEmpty(uri.UserInfo)
           && TrustedReleasePageHosts.Contains(uri.Host);

    public static bool IsValidSha256Hex(string? hash)
        => TryNormalizeSha256(hash, out _);

    public static bool TryNormalizeSha256(string? hash, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(hash)) return false;

        var s = hash.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            s = s[7..].Trim();

        if (s.Length != 64) return false;

        Span<char> lower = stackalloc char[64];
        for (var i = 0; i < 64; i++)
        {
            var c = s[i];
            if (c is >= '0' and <= '9') lower[i] = c;
            else if (c is >= 'a' and <= 'f') lower[i] = c;
            else if (c is >= 'A' and <= 'F') lower[i] = (char)(c + 32);
            else return false;
        }

        normalized = new string(lower);
        return true;
    }

    public static UpdateInfo? ParseManifestJson(string? json) => ParseManifestJson(json, CurrentArtifactRid);

    /// <summary>
    /// 按目标架构解析清单。x64 读顶层字段（老客户端只认这些，保持不变）；
    /// 其他架构只读 <c>artifacts["&lt;rid&gt;"]</c>，缺失时不给下载地址 ——
    /// 宁可退回"去发布页手动下载"，也绝不把 x64 产物交给 ARM64 客户端。
    /// </summary>
    internal static UpdateInfo? ParseManifestJson(string? json, string rid)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var rawVersion = ReadString(root, "version") ?? ReadString(root, "tag");
            if (!TryParseSemVer(rawVersion, out var parsedVer)) return null;

            var version = parsedVer.ToString();
            var rawTag = ReadString(root, "tag");
            var tag = !string.IsNullOrWhiteSpace(rawTag) ? rawTag.Trim() : $"v{version}";

            DateTimeOffset? publishedAt = null;
            var rawPublished = ReadString(root, "publishedAt");
            if (!string.IsNullOrWhiteSpace(rawPublished)
                && DateTimeOffset.TryParse(rawPublished, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                publishedAt = dt;
            }

            var rawReleaseUrl = ReadString(root, "releaseUrl");
            var releaseUrl = IsTrustedReleasePageUrl(rawReleaseUrl)
                ? rawReleaseUrl!.Trim()
                : $"https://github.com/Miruku-H/Shima/releases/tag/{Uri.EscapeDataString(tag)}";

            var notesZh = ReadString(root, "notesZh")?.Trim() ?? string.Empty;
            var notesEn = ReadString(root, "notesEn")?.Trim() ?? string.Empty;

            var artifact = root;
            var hasArtifact = true;
            if (!string.Equals(rid, RidX64, StringComparison.OrdinalIgnoreCase))
            {
                hasArtifact = root.TryGetProperty("artifacts", out var artifacts)
                    && artifacts.ValueKind == JsonValueKind.Object
                    && artifacts.TryGetProperty(rid, out artifact)
                    && artifact.ValueKind == JsonValueKind.Object;
            }

            var exeSha = hasArtifact && TryNormalizeSha256(ReadString(artifact, "exeSha256"), out var normExe) ? normExe : null;
            var brSha = hasArtifact && TryNormalizeSha256(ReadString(artifact, "brSha256"), out var normBr) ? normBr : null;
            var exeSize = hasArtifact ? Math.Max(0L, ReadInt64(artifact, "exeSize")) : 0L;
            var brSize = hasArtifact ? Math.Max(0L, ReadInt64(artifact, "brSize")) : 0L;

            var trustedUrls = new List<string>();
            if (hasArtifact && artifact.TryGetProperty("urls", out var urlsProp) && urlsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in urlsProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var candidate = item.GetString()?.Trim();
                    if (IsTrustedDownloadUrl(candidate) && !trustedUrls.Contains(candidate!, StringComparer.OrdinalIgnoreCase))
                        trustedUrls.Add(candidate!);
                }
            }

            var orderedUrls = OrderDownloadUrls(trustedUrls, hasValidBrSha: brSha is not null);

            return new UpdateInfo(
                Version: version,
                Tag: tag,
                PublishedAt: publishedAt,
                ReleaseUrl: releaseUrl,
                NotesZh: notesZh,
                NotesEn: notesEn,
                ExeSha256: exeSha,
                ExeSize: exeSize,
                BrSha256: brSha,
                BrSize: brSize,
                Urls: orderedUrls,
                IsPreview: false);
        }
        catch
        {
            return null;
        }
    }

    public static UpdateInfo? ParseGithubReleaseJson(string? json, out string? sha256SumsAssetUrl)
        => ParseGithubReleaseJson(json, CurrentArtifactRid, out sha256SumsAssetUrl);

    internal static UpdateInfo? ParseGithubReleaseJson(string? json, string rid, out string? sha256SumsAssetUrl)
    {
        var exeName = ExeAssetName(rid);
        var brName = exeName + ".br";
        sha256SumsAssetUrl = null;
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (ReadBool(root, "draft") || ReadBool(root, "prerelease"))
                return null;

            var rawTag = ReadString(root, "tag_name");
            if (!TryParseSemVer(rawTag, out var parsedVer)) return null;

            var version = parsedVer.ToString();
            var tag = rawTag!.Trim();

            DateTimeOffset? publishedAt = null;
            var rawPublished = ReadString(root, "published_at");
            if (!string.IsNullOrWhiteSpace(rawPublished)
                && DateTimeOffset.TryParse(rawPublished, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                publishedAt = dt;
            }

            var rawHtmlUrl = ReadString(root, "html_url");
            var releaseUrl = IsTrustedReleasePageUrl(rawHtmlUrl)
                ? rawHtmlUrl!.Trim()
                : $"https://github.com/Miruku-H/Shima/releases/tag/{Uri.EscapeDataString(tag)}";

            var body = ReadString(root, "body")?.Trim() ?? string.Empty;

            string? exeUrl = null;
            string? brUrl = null;
            long exeSize = 0;
            long brSize = 0;
            string? exeSha = null;
            string? brSha = null;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = ReadString(asset, "name")?.Trim();
                    var dlUrl = ReadString(asset, "browser_download_url")?.Trim();
                    if (string.IsNullOrEmpty(name) || !IsTrustedDownloadUrl(dlUrl)) continue;

                    var size = Math.Max(0L, ReadInt64(asset, "size"));
                    var digest = TryNormalizeSha256(ReadString(asset, "digest"), out var normDigest) ? normDigest : null;

                    if (string.Equals(name, brName, StringComparison.OrdinalIgnoreCase))
                    {
                        brUrl = dlUrl;
                        brSize = size;
                        brSha ??= digest;
                    }
                    else if (string.Equals(name, exeName, StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = dlUrl;
                        exeSize = size;
                        exeSha ??= digest;
                    }
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        sha256SumsAssetUrl = dlUrl;
                    }
                }
            }

            var urls = new List<string>(2);
            if (brUrl is not null) urls.Add(brUrl);
            if (exeUrl is not null) urls.Add(exeUrl);

            return new UpdateInfo(
                Version: version,
                Tag: tag,
                PublishedAt: publishedAt,
                ReleaseUrl: releaseUrl,
                NotesZh: body,
                NotesEn: body,
                ExeSha256: exeSha,
                ExeSize: exeSize,
                BrSha256: brSha,
                BrSize: brSize,
                Urls: OrderDownloadUrls(urls, hasValidBrSha: brSha is not null),
                IsPreview: false);
        }
        catch
        {
            return null;
        }
    }

    internal static (string? ExeSha256, string? BrSha256) ParseSha256Sums(string? content)
        => ParseSha256Sums(content, CurrentArtifactRid);

    internal static (string? ExeSha256, string? BrSha256) ParseSha256Sums(string? content, string rid)
    {
        var exeName = ExeAssetName(rid);
        if (string.IsNullOrWhiteSpace(content)) return (null, null);

        string? exeSha = null;
        string? brSha = null;

        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 66) continue;

            var sepIdx = line.IndexOfAny([' ', '\t']);
            if (sepIdx != 64) continue;

            if (!TryNormalizeSha256(line[..64], out var hash)) continue;

            var fileName = line[64..].Trim().TrimStart('*');
            if (string.Equals(fileName, exeName, StringComparison.OrdinalIgnoreCase))
                exeSha = hash;
            else if (string.Equals(fileName, exeName + ".br", StringComparison.OrdinalIgnoreCase))
                brSha = hash;
        }

        return (exeSha, brSha);
    }

    public static UpdateInfo CreatePreviewUpdateInfo(string? versionOverride = null, string? currentVersion = null)
    {
        var baseVer = !string.IsNullOrWhiteSpace(currentVersion) ? currentVersion : GetCurrentAppVersion();
        string previewVer;

        if (!string.IsNullOrWhiteSpace(versionOverride)
            && TryParseSemVer(versionOverride, out var parsedOverride))
        {
            previewVer = parsedOverride.ToString();
        }
        else if (TryParseSemVer(baseVer, out var curr))
        {
            previewVer = new SemVer(curr.Major, curr.Minor + 1, 0).ToString();
        }
        else
        {
            previewVer = "9.9.9";
        }

        return new UpdateInfo(
            Version: previewVer,
            Tag: $"v{previewVer}",
            PublishedAt: DateTimeOffset.UtcNow,
            ReleaseUrl: ReleasesPageUrl,
            NotesZh: "更新动画预览：在启动时以手写墨迹提示新版本，点击即可进入设置页查看详情（仅预览，不会修改本地程序）。",
            NotesEn: "Update animation preview: announces new versions on launch with a handwritten reveal; click to review details in Settings (preview only — will not modify local files).",
            ExeSha256: null,
            ExeSize: 0,
            BrSha256: null,
            BrSize: 0,
            Urls: [],
            IsPreview: true);
    }

    public static UpdateInfo? TryCreatePreviewUpdateFromEnvironment(string? currentVersion = null)
    {
        var raw = Environment.GetEnvironmentVariable(PreviewUpdateEnvVar);
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();
        if (trimmed.Equals("0", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return CreatePreviewUpdateInfo(
            versionOverride: TryParseSemVer(trimmed, out _) ? trimmed : null,
            currentVersion: currentVersion);
    }

    internal static (bool Ok, string? ErrorCode, string? ErrorDetail) VerifyAndDecompressBrotliToExe(
        string brPath,
        string expectedBrSha256,
        string expectedExeSha256,
        string outExePath,
        string? precomputedBrSha256 = null)
    {
        if (!TryNormalizeSha256(expectedBrSha256, out var normBr)
            || !TryNormalizeSha256(expectedExeSha256, out var normExe))
        {
            return (false, "hash_missing", "Missing valid SHA-256 digest.");
        }

        var actualBrHash = precomputedBrSha256 ?? ComputeFileSha256(brPath);
        if (!string.Equals(actualBrHash, normBr, StringComparison.OrdinalIgnoreCase))
            return (false, "hash_mismatch", "Compressed archive SHA-256 mismatch.");

        try
        {
            using var inFs = new FileStream(brPath, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferSize);
            using var brotli = new BrotliStream(inFs, CompressionMode.Decompress);
            using var outFs = new FileStream(outExePath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferSize);
            using var exeHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = new byte[DownloadBufferSize];
            long totalWritten = 0;
            int read;
            while ((read = brotli.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalWritten += read;
                if (totalWritten > MaxDecompressedExeBytes)
                    return (false, "decompress_failed", "Decompressed executable exceeds size limit.");

                outFs.Write(buffer, 0, read);
                exeHasher.AppendData(buffer, 0, read);
            }

            outFs.Flush(flushToDisk: true);
            var actualExeHash = Convert.ToHexString(exeHasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualExeHash, normExe, StringComparison.OrdinalIgnoreCase))
                return (false, "hash_mismatch", "Decompressed executable SHA-256 mismatch.");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return (false, "decompress_failed", ex.GetType().Name);
        }

        if (!IsExecutableForRid(outExePath, CurrentArtifactRid))
            return (false, "invalid_executable", "Decompressed file is not a valid Windows executable.");

        return (true, null, null);
    }

    internal static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferSize);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ===== 内部网络与 IO 辅助 =====

    private async Task<(UpdateInfo? Info, string? ErrorCode, string? ErrorDetail)> FetchLatestUpdateInfoAsync(CancellationToken ct)
    {
        // 依次尝试 3 个免 GitHub API 限流的静态清单源（均强制校验配对 .sig 的 Ed25519 签名，绝不降级到未签名源）
        string[] manifestUrls =
        [
            PrimaryManifestUrl,
            FallbackReleaseManifestUrl,
            FallbackRawManifestUrl,
        ];

        string? bestErrCode = null;
        string? bestErrDetail = null;

        void RecordError(string code, string detail)
        {
            if (GetManifestFetchErrorPriority(code) > GetManifestFetchErrorPriority(bestErrCode))
            {
                bestErrCode = code;
                bestErrDetail = detail;
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ManifestTimeout);
        foreach (var manifestUrl in manifestUrls)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) break;
            byte[]? manifestBytes;
            try
            {
                manifestBytes = await FetchSmallBytesAsync(
                    manifestUrl,
                    acceptHeader: "application/json, text/plain, */*",
                    maxBytes: MaxManifestBytes,
                    deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Diag.Log($"[update] 拉取更新清单失败 ({manifestUrl}): {ex.GetType().Name}");
                RecordError("network", ex.GetType().Name);
                continue;
            }

            if (manifestBytes is null || manifestBytes.Length == 0)
            {
                RecordError("network", "Empty manifest response.");
                continue;
            }

            var sigUrl = manifestUrl + ".sig";
            byte[]? sigBytes;
            try
            {
                sigBytes = await FetchSmallBytesAsync(
                    sigUrl,
                    acceptHeader: "application/octet-stream, */*",
                    maxBytes: ManifestSignatureLength,
                    deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidDataException ex)
            {
                Diag.Log($"[update] 更新清单签名长度异常 ({sigUrl}): {ex.Message}");
                RecordError("signature_invalid", "Manifest signature length is invalid.");
                continue;
            }
            catch (Exception ex)
            {
                Diag.Log($"[update] 更新清单签名缺失或拉取失败 ({sigUrl}): {ex.GetType().Name}");
                RecordError("signature_missing", $"Manifest signature missing or unreachable ({ex.GetType().Name}).");
                continue;
            }

            ct.ThrowIfCancellationRequested();
            if (sigBytes is null)
            {
                Diag.Log($"[update] 更新清单签名缺失 ({sigUrl})");
                RecordError("signature_missing", "Manifest signature missing.");
                continue;
            }

            if (sigBytes.Length != ManifestSignatureLength)
            {
                Diag.Log($"[update] 更新清单签名长度无效 ({sigUrl}): {sigBytes.Length} bytes");
                RecordError("signature_invalid", $"Manifest signature length invalid ({sigBytes.Length} bytes).");
                continue;
            }

            var pubKey = ManifestPublicKeyOverrideForTest is { } overrideKey
                ? overrideKey.Span
                : PinnedManifestPublicKeyBytes.AsSpan();
            if (!Ed25519Verifier.Verify(pubKey, manifestBytes, sigBytes))
            {
                Diag.Log($"[update] 更新清单 Ed25519 签名校验失败 ({manifestUrl})");
                RecordError("signature_invalid", "Manifest Ed25519 signature verification failed.");
                continue;
            }

            var manifestJson = Encoding.UTF8.GetString(manifestBytes);
            var parsed = ParseManifestJson(manifestJson);
            if (parsed is not null)
            {
                if (Uri.TryCreate(manifestUrl, UriKind.Absolute, out var okUri))
                    _lastManifestSourceHost = okUri.Host;
                return (parsed, null, null);
            }

            Diag.Log($"[update] 已验签清单 JSON 解析失败 ({manifestUrl})");
            RecordError("invalid_manifest", "Signed manifest JSON is invalid.");
        }

        ct.ThrowIfCancellationRequested();
        return (null, bestErrCode ?? "network", bestErrDetail ?? "Failed to verify update manifest.");
    }

    private static int GetManifestFetchErrorPriority(string? errorCode) => errorCode switch
    {
        "signature_invalid" => 4,
        "signature_missing" => 3,
        "invalid_manifest" => 2,
        "network" => 1,
        _ => 0,
    };

    private async Task<byte[]?> FetchSmallBytesAsync(string url, string acceptHeader, long maxBytes, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        if (_customHandler is not null)
        {
            var client = _customHttp ??= CreateCustomClient(Timeout.InfiniteTimeSpan);
            return await SendAndReadBytesAsync(client, uri, acceptHeader, maxBytes, ct).ConfigureAwait(false);
        }

        var useProxyFirst = _preferProxy && FastHttp.HasSystemProxyFor(uri);
        var firstClient = useProxyFirst ? GetProxyManifestHttp() : GetDirectManifestHttp();

        try
        {
            return await SendAndReadBytesAsync(firstClient, uri, acceptHeader, maxBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (useProxyFirst)
            {
                // 代理通道失败则切回直连
                var direct = GetDirectManifestHttp();
                var bytes = await SendAndReadBytesAsync(direct, uri, acceptHeader, maxBytes, ct).ConfigureAwait(false);
                _preferProxy = false;
                return bytes;
            }

            if (!FastHttp.HasSystemProxyFor(uri)) throw;

            var proxy = GetProxyManifestHttp();
            var proxyBytes = await SendAndReadBytesAsync(proxy, uri, acceptHeader, maxBytes, ct).ConfigureAwait(false);
            _preferProxy = true;
            return proxyBytes;
        }
    }

    // ResponseHeadersRead 在收到响应头后结束 HttpClient.Timeout 的保护。还要处理忽略
    // CancellationToken 的流：停止等待并释放操作锁，迟到的响应仅释放，绝不再写文件或发布进度。
    private static async Task<T> AwaitNetworkAsync<T>(Task<T> pending, CancellationToken token)
    {
        try
        {
            return await pending.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = DiscardLateResultAsync(pending);
            throw;
        }

        static async Task DiscardLateResultAsync(Task<T> task)
        {
            try
            {
                if (await task.ConfigureAwait(false) is IDisposable resource) resource.Dispose();
            }
            catch { } // 已取消的网络操作可能延后报错。
        }
    }

    private static ValueTask<int> ReadChunkAsync(Stream stream, Memory<byte> buffer,
        CancellationTokenSource idle, TimeSpan timeout)
    {
        idle.Token.ThrowIfCancellationRequested();
        idle.CancelAfter(timeout);
        var read = stream.ReadAsync(buffer, idle.Token);
        return read.IsCompletedSuccessfully ? read : new(AwaitNetworkAsync(read.AsTask(), idle.Token));
    }

    private async Task<byte[]> SendAndReadBytesAsync(
        HttpClient client,
        Uri uri,
        string acceptHeader,
        long maxBytes,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", FastHttp.UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", acceptHeader);

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(ManifestIdleTimeout);
        using var resp = await AwaitNetworkAsync(
            client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token), idle.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}", null, resp.StatusCode);

        if (resp.Content.Headers.ContentLength is { } contentLen && contentLen > maxBytes)
            throw new InvalidDataException("Response too large.");

        idle.CancelAfter(ManifestIdleTimeout);
        await using var stream = await AwaitNetworkAsync(
            resp.Content.ReadAsStreamAsync(idle.Token), idle.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await ReadChunkAsync(stream, buffer, idle, ManifestIdleTimeout).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidDataException("Response exceeded limit.");
            ms.Write(buffer, 0, read);
        }

        idle.Token.ThrowIfCancellationRequested();
        if (resp.Content.Headers.ContentLength is { } expected && ms.Length != expected)
            throw new InvalidDataException("Incomplete response body.");
        return ms.ToArray();
    }

    private async Task<(bool Ok, string? Sha256, string? ErrorCode, string? ErrorDetail)> DownloadFileToDiskAsync(
        string url,
        string destPath,
        long fallbackTotalBytes,
        Action<long, long> onProgress,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var initialUri) || !IsTrustedDownloadUrl(initialUri))
            return (false, null, "untrusted_url", "Untrusted download URL.");

        if (_customHandler is not null)
        {
            var client = _customHttp ??= CreateCustomClient(Timeout.InfiniteTimeSpan);
            return await DownloadWithValidatedRedirectsAsync(client, initialUri, destPath, fallbackTotalBytes, onProgress, ct)
                .ConfigureAwait(false);
        }

        var useProxyFirst = _preferProxy && FastHttp.HasSystemProxyFor(initialUri);
        var firstClient = useProxyFirst ? GetProxyDownloadHttp() : GetDirectDownloadHttp();
        var result = await DownloadWithValidatedRedirectsAsync(firstClient, initialUri, destPath, fallbackTotalBytes, onProgress, ct)
            .ConfigureAwait(false);

        if (result.Ok || ct.IsCancellationRequested || result.ErrorCode == "untrusted_url")
            return result;

        if (!useProxyFirst && !FastHttp.HasSystemProxyFor(initialUri))
            return result;

        TryDeleteFileQuietly(destPath);
        var fallbackClient = useProxyFirst ? GetDirectDownloadHttp() : GetProxyDownloadHttp();
        var retry = await DownloadWithValidatedRedirectsAsync(fallbackClient, initialUri, destPath, fallbackTotalBytes, onProgress, ct)
            .ConfigureAwait(false);

        if (retry.Ok)
            _preferProxy = !useProxyFirst;

        return retry;
    }

    private async Task<(bool Ok, string? Sha256, string? ErrorCode, string? ErrorDetail)> DownloadWithValidatedRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        string destPath,
        long fallbackTotalBytes,
        Action<long, long> onProgress,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        HttpResponseMessage? resp = null;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsTrustedDownloadUrl(currentUri))
                    return (false, null, "untrusted_url", $"Redirect blocked: untrusted host {currentUri.Host}.");

                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.TryAddWithoutValidation("User-Agent", FastHttp.UserAgent);

                idle.Token.ThrowIfCancellationRequested();
                var headerWait = DownloadHeadersTimeout < DownloadIdleTimeout ? DownloadHeadersTimeout : DownloadIdleTimeout;
                idle.CancelAfter(headerWait);
                resp = await AwaitNetworkAsync(
                    client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token), idle.Token).ConfigureAwait(false);

                if (IsRedirectStatus(resp.StatusCode) && resp.Headers.Location is { } loc)
                {
                    var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    resp.Dispose();
                    resp = null;

                    if (!IsTrustedDownloadUrl(nextUri))
                        return (false, null, "untrusted_url", $"Redirect target host is not trusted: {nextUri.Host}.");

                    currentUri = nextUri;
                    continue;
                }

                break;
            }

            if (resp is null)
                return (false, null, "network", "Too many redirects.");

            if (resp.RequestMessage?.RequestUri is { } finalUri && !IsTrustedDownloadUrl(finalUri))
                return (false, null, "untrusted_url", $"Final host is not trusted: {finalUri.Host}.");

            if (!resp.IsSuccessStatusCode)
                return (false, null, "network", $"HTTP {(int)resp.StatusCode}");

            var contentLength = resp.Content.Headers.ContentLength;
            if (contentLength is > MaxDownloadBytes)
                return (false, null, "size_limit", "Remote file exceeds maximum allowed update size.");

            var totalBytes = contentLength is > 0 ? contentLength.Value : fallbackTotalBytes;

            idle.CancelAfter(DownloadIdleTimeout);
            await using var netStream = await AwaitNetworkAsync(
                resp.Content.ReadAsStreamAsync(idle.Token), idle.Token).ConfigureAwait(false);
            await using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferSize, useAsync: true);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = new byte[DownloadBufferSize];
            long received = 0;
            long lastReportedBytes = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;

            int read;
            while ((read = await ReadChunkAsync(netStream, buffer, idle, DownloadIdleTimeout).ConfigureAwait(false)) > 0)
            {
                received += read;
                if (received > MaxDownloadBytes)
                    return (false, null, "size_limit", "Download exceeded maximum allowed update size.");

                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                hasher.AppendData(buffer, 0, read);

                var nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= ProgressReportMinIntervalMs
                    || received - lastReportedBytes >= ProgressReportMinDeltaBytes)
                {
                    lastReportMs = nowMs;
                    lastReportedBytes = received;
                    onProgress(received, totalBytes > 0 ? Math.Max(totalBytes, received) : 0);
                }
            }

            idle.Token.ThrowIfCancellationRequested();
            if (contentLength is { } expected && received != expected)
                return (false, null, "network", "Incomplete download.");
            await fileStream.FlushAsync(ct).ConfigureAwait(false);
            onProgress(received, totalBytes > 0 ? Math.Max(totalBytes, received) : received);

            var hex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            return (true, hex, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, null, "network", "Update download stalled.");
        }
        catch (Exception ex)
        {
            return (false, null, "network", ex.GetType().Name);
        }
        finally
        {
            resp?.Dispose();
        }
    }

    private HttpClient GetDirectManifestHttp()
        => _directManifestHttp ??= FastHttp.CreateClient(ManifestTimeout, bypassProxy: true);

    private HttpClient GetProxyManifestHttp()
        => _proxyManifestHttp ??= FastHttp.CreateClient(ManifestTimeout, bypassProxy: false);

    private HttpClient GetDirectDownloadHttp()
        => _directDownloadHttp ??= CreateBinaryDownloadClient(bypassProxy: true);

    private HttpClient GetProxyDownloadHttp()
        => _proxyDownloadHttp ??= CreateBinaryDownloadClient(bypassProxy: false);

    private HttpClient CreateCustomClient(TimeSpan timeout)
        => new(_customHandler!, disposeHandler: false) { Timeout = timeout };

    private HttpClient CreateBinaryDownloadClient(bool bypassProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = !bypassProxy,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

        if (bypassProxy)
        {
            handler.ConnectCallback = ConnectIpv4FirstAsync;
        }

        return new HttpClient(handler, disposeHandler: true) { Timeout = DownloadTimeout };
    }

    private static async ValueTask<Stream> ConnectIpv4FirstAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        if (IPAddress.TryParse(host, out var literal))
            return await ConnectSocketAsync(literal, port, ct).ConfigureAwait(false);

        var raw = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (raw.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        var ordered = FastHttp.OrderAddressesIpv4First(raw);
        Exception? lastErr = null;
        foreach (var addr in ordered)
        {
            try
            {
                return await ConnectSocketAsync(addr, port, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lastErr = ex;
            }
        }

        throw lastErr ?? new SocketException((int)SocketError.TimedOut);
    }

    private static async ValueTask<Stream> ConnectSocketAsync(IPAddress addr, int port, CancellationToken ct)
    {
        var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(new IPEndPoint(addr, port), timeoutCts.Token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private UpdateSnapshot PublishSnapshot(UpdateSnapshot next)
    {
        lock (_stateGate)
        {
            _snapshot = next;
        }

        if (!_disposed)
            SnapshotChanged?.Invoke(next);

        return next;
    }

    private string? ResolveTargetExePath()
        => !string.IsNullOrWhiteSpace(_targetExeOverride)
            ? _targetExeOverride
            : Environment.ProcessPath;

    private string GetStagingRoot()
        => !string.IsNullOrWhiteSpace(_stagingRootOverride)
            ? _stagingRootOverride
            : GetDefaultStagingRoot();

    internal static string GetDefaultStagingRoot()
        => Path.Combine(Path.GetTempPath(), UpdateTempFolderName);

    internal const string DomesticMirrorHost = "shima.miruku.tech";

    /// <summary>
    /// 判断当前是否应优先走国内直连镜像（<c>shima.miruku.tech</c>）：
    /// - 若刚完成清单校验时官网不可达、最终靠 GitHub 清单成功（例如校园网白名单拦截自建域名），直接优先走 GitHub 避免重复超时；
    /// - 若处于国内地区/语言/时区环境（纯本地判定，零遥测），优先走国内 Cloudflare 镜像，失败自动切换回 GitHub；
    /// - 海外环境默认优先直连 GitHub，失败自动回落官网镜像。
    /// </summary>
    internal static bool ShouldPreferDomesticMirror(
        string? lastManifestSourceHost,
        bool preferProxy,
        bool isChinaEnvironment)
    {
        if (!string.IsNullOrWhiteSpace(lastManifestSourceHost)
            && !string.Equals(lastManifestSourceHost, DomesticMirrorHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return isChinaEnvironment;
    }

    internal static bool IsChinaEnvironment()
    {
        try
        {
            if (string.Equals(RegionInfo.CurrentRegion.TwoLetterISORegionName, "CN", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }

        if (string.Equals(CultureInfo.CurrentUICulture.Name, "zh-CN", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            if (string.Equals(TimeZoneInfo.Local.Id, "China Standard Time", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }

        return false;
    }

    /// <summary>
    /// 将受信任的 GitHub Release 附件地址映射为对应的国内官网镜像地址（供仅含 GitHub 链接的旧清单自动补齐国内线路）。
    /// 下载产物仍强制核对 Ed25519 签名清单中的 64 位 SHA-256。
    /// </summary>
    internal static string? TryBuildDomesticMirrorUrl(string? githubReleaseUrl)
    {
        if (string.IsNullOrWhiteSpace(githubReleaseUrl)
            || !Uri.TryCreate(githubReleaseUrl.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        const string prefix = "/Miruku-H/Shima/releases/download/";
        if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var rest = uri.AbsolutePath[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash >= rest.Length - 1 || rest.IndexOf('/', slash + 1) >= 0)
            return null;

        var tag = rest[..slash];
        var file = rest[(slash + 1)..];
        if (!IsMirrorSupportedAssetName(file))
            return null;

        return $"https://{DomesticMirrorHost}/download/{tag}/{file}";
    }

    private static bool IsMirrorSupportedAssetName(string fileName)
        => string.Equals(fileName, "Shima.exe", StringComparison.Ordinal)
           || string.Equals(fileName, "Shima.exe.br", StringComparison.Ordinal)
           || string.Equals(fileName, "Shima-arm64.exe", StringComparison.Ordinal)
           || string.Equals(fileName, "Shima-arm64.exe.br", StringComparison.Ordinal);

    private static bool IsDomesticMirrorUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && string.Equals(uri.Host, DomesticMirrorHost, StringComparison.OrdinalIgnoreCase);

    internal static List<(string Url, bool IsBrotli)> SelectDownloadCandidates(
        UpdateInfo info,
        bool preferDomesticMirror = false,
        bool synthesizeDomesticMirror = false)
    {
        var expanded = new List<string>(info.Urls.Count + 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var trimmed = candidate.Trim();
            if (IsTrustedDownloadUrl(trimmed) && seen.Add(trimmed))
                expanded.Add(trimmed);
        }

        foreach (var url in info.Urls)
        {
            AddUnique(url);
            if (synthesizeDomesticMirror)
                AddUnique(TryBuildDomesticMirrorUrl(url));
        }

        var list = new List<(string Url, bool IsBrotli)>(expanded.Count);
        var hasValidBrSha = IsValidSha256Hex(info.BrSha256);

        void AppendTier(bool brotliTier)
        {
            // 先按环境偏好排首选线路（国内优先 shima.miruku.tech，海外/校园网白名单优先 github.com），再排备用线路自动切换
            foreach (var url in expanded)
            {
                if (IsBrotliUrl(url) == brotliTier && IsDomesticMirrorUrl(url) == preferDomesticMirror)
                    list.Add((url, brotliTier));
            }
            foreach (var url in expanded)
            {
                if (IsBrotliUrl(url) == brotliTier && IsDomesticMirrorUrl(url) != preferDomesticMirror)
                    list.Add((url, brotliTier));
            }
        }

        if (hasValidBrSha)
            AppendTier(brotliTier: true);

        AppendTier(brotliTier: false);
        return list;
    }

    private static IReadOnlyList<string> OrderDownloadUrls(IReadOnlyList<string> urls, bool hasValidBrSha)
    {
        if (urls.Count <= 1) return urls;

        var ordered = new List<string>(urls.Count);
        if (hasValidBrSha)
        {
            foreach (var u in urls)
                if (IsBrotliUrl(u)) ordered.Add(u);
        }

        foreach (var u in urls)
            if (!IsBrotliUrl(u)) ordered.Add(u);

        if (!hasValidBrSha)
        {
            foreach (var u in urls)
                if (IsBrotliUrl(u)) ordered.Add(u);
        }

        return ordered;
    }

    private static bool IsBrotliUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.AbsolutePath.EndsWith(".br", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRedirectStatus(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsVersionSkipped(string candidateVersion, string? skippedVersion)
        => !string.IsNullOrWhiteSpace(skippedVersion)
           && CompareVersions(candidateVersion, skippedVersion) == 0;

    private static bool IsDotnetHostExe(string path)
        => string.Equals(Path.GetFileName(path), "dotnet.exe", StringComparison.OrdinalIgnoreCase);

    // ── 多架构产物 ──────────────────────────────────────────────
    // x64 沿用历史文件名 Shima.exe 与清单顶层字段（老客户端只认这些）；
    // ARM64 产物叫 Shima-arm64.exe，清单里放在 artifacts["win-arm64"]，同在 Ed25519 签名覆盖内。

    internal const string RidX64 = "win-x64";
    internal const string RidArm64 = "win-arm64";

    internal const ushort PeMachineAmd64 = 0x8664;
    internal const ushort PeMachineArm64 = 0xAA64;

    /// <summary>当前进程的产物架构。x64 转译运行的 x64 进程报 X64，正好对应它该拿的产物。</summary>
    internal static string CurrentArtifactRid
        => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            == System.Runtime.InteropServices.Architecture.Arm64 ? RidArm64 : RidX64;

    internal static string ExeAssetName(string rid)
        => string.Equals(rid, RidArm64, StringComparison.OrdinalIgnoreCase) ? "Shima-arm64.exe" : "Shima.exe";

    internal static ushort ExpectedPeMachine(string rid)
        => string.Equals(rid, RidArm64, StringComparison.OrdinalIgnoreCase) ? PeMachineArm64 : PeMachineAmd64;

    /// <summary>读 PE 头的 Machine 字段：MZ → e_lfanew(0x3C) → "PE\0\0" → Machine。</summary>
    internal static bool TryReadPeMachine(Stream stream, out ushort machine)
    {
        machine = 0;
        Span<byte> buf = stackalloc byte[64];
        if (stream.ReadAtLeast(buf, 64, throwOnEndOfStream: false) < 64) return false;
        if (buf[0] != (byte)'M' || buf[1] != (byte)'Z') return false;

        var peOffset = BitConverter.ToInt32(buf[0x3C..]);
        if (peOffset < 64 || peOffset > 4096) return false;

        stream.Position = peOffset;
        Span<byte> pe = stackalloc byte[6];
        if (stream.ReadAtLeast(pe, 6, throwOnEndOfStream: false) < 6) return false;
        if (pe[0] != (byte)'P' || pe[1] != (byte)'E' || pe[2] != 0 || pe[3] != 0) return false;

        machine = BitConverter.ToUInt16(pe[4..]);
        return true;
    }

    /// <summary>
    /// 下载/解压后的 exe 必须是本机架构：只看 MZ 的话，x64 包会被当成合法更新覆盖到 ARM64 客户端（或反之）。
    /// </summary>
    internal static bool IsExecutableForRid(string filePath, string rid)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryReadPeMachine(fs, out var machine) && machine == ExpectedPeMachine(rid);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeVersionString(string version)
        => TryParseSemVer(version, out var v) ? v.ToString() : version.Trim().TrimStart('v', 'V');

    private static string SanitizeVersionToken(string version)
    {
        var sb = new StringBuilder(version.Length);
        foreach (var ch in version)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_')
                sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "update";
    }

    private static string[] BuildApplyHelperArgs(
        int pid,
        string targetExePath,
        string expectedSha256,
        bool preserveAutoStart,
        string? fromVersion = null)
    {
        var list = new List<string>(8)
        {
            "--apply-update",
            pid.ToString(CultureInfo.InvariantCulture),
            targetExePath,
            "--expected-sha256",
            expectedSha256,
        };
        if (!string.IsNullOrWhiteSpace(fromVersion))
        {
            list.Add("--from-version");
            list.Add(SanitizeVersionToken(fromVersion));
        }
        if (preserveAutoStart)
            list.Add("--autostart");
        return [.. list];
    }

    private static bool TryInvokeLaunch(
        string exePath,
        string[] args,
        Func<string, string[], bool>? launchCallbackOverride)
    {
        if (launchCallbackOverride is not null)
        {
            try
            {
                return launchCallbackOverride(exePath, args);
            }
            catch (Exception ex)
            {
                Diag.Log($"[update-apply] 重拉回调异常 ({exePath}): {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        return LaunchProcessWithArgs(exePath, args);
    }

    private static bool TryFallbackRelaunch(
        string exePath,
        string[] args,
        Func<string, string[], bool>? launchCallbackOverride)
    {
        if (launchCallbackOverride is not null)
            return TryInvokeLaunch(exePath, args, launchCallbackOverride);

        if (LaunchProcessWithArgs(exePath, args))
            return true;

        // 刚替换/回滚后的 exe 可能被杀毒软件短暂锁住扫描，短等后再重试并回落 ShellExecute
        Thread.Sleep(350);
        if (LaunchProcessWithArgs(exePath, args))
            return true;

        return LaunchProcessWithShellExecute(exePath, args);
    }

    private static bool LaunchProcessWithArgs(string exePath, string[] args)
    {
        using var process = StartProcessWithArgs(exePath, args);
        return process is not null;
    }

    private static Process? StartProcessWithArgs(string exePath, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            return Process.Start(psi);
        }
        catch (Exception ex)
        {
            Diag.Log($"[update-apply] 启动目标进程失败 ({exePath}): {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static bool LaunchProcessWithShellExecute(string exePath, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                Arguments = args.Length > 0 ? string.Join(' ', args) : string.Empty,
            };
            return Process.Start(psi) is not null;
        }
        catch (Exception ex)
        {
            Diag.Log($"[update-apply] ShellExecute 兜底拉起失败 ({exePath}): {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void WaitForProcessExitBestEffort(int pid, int timeoutMs)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                proc.WaitForExit(timeoutMs);
        }
        catch (ArgumentException)
        {
            // 进程已退出
        }
        catch (InvalidOperationException)
        {
            // 进程已退出
        }
        catch
        {
            // 权限受限时退回文件解锁重试
        }
    }

    private static void WaitForFileWritableBestEffort(string path, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(150);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(150);
            }
        }
    }

    private static string BuildUniqueBackupPath(string fullTarget)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var candidate = $"{fullTarget}.backup-{stamp}";
        var suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = $"{fullTarget}.backup-{stamp}-{suffix}";
            suffix++;
        }
        return candidate;
    }

    private static void CopyFileWithRetry(string source, string dest, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Copy(source, dest, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && sw.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(150);
            }
        }
    }

    private static void CopyFileWriteThrough(string source, string dest)
    {
        using var inFs = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferSize);
        using var outFs = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, DownloadBufferSize, FileOptions.WriteThrough);
        inFs.CopyTo(outFs, DownloadBufferSize);
        outFs.Flush(flushToDisk: true);
    }

    private static void ReplaceTargetFileWithRetry(string sameDirTmp, string fullTarget, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (File.Exists(fullTarget))
                {
                    try
                    {
                        File.Replace(sameDirTmp, fullTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    catch (Exception ex) when ((ex is PlatformNotSupportedException or IOException) && File.Exists(sameDirTmp))
                    {
                        File.Move(sameDirTmp, fullTarget, overwrite: true);
                    }
                }
                else
                {
                    File.Move(sameDirTmp, fullTarget, overwrite: true);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && sw.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(150);
            }
        }
    }

    private static bool RollbackFromBackup(string? backupPath, string fullTarget)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath)) return false;
        try
        {
            var rollbackTmp = $"{fullTarget}.{Guid.NewGuid():N}.rollback";
            try
            {
                CopyFileWriteThrough(backupPath, rollbackTmp);
                ReplaceTargetFileWithRetry(rollbackTmp, fullTarget, FileUnlockRetryMs);
                return true;
            }
            finally
            {
                TryDeleteFileQuietly(rollbackTmp);
            }
        }
        catch
        {
            try
            {
                File.Copy(backupPath, fullTarget, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                Diag.Log($"[update-apply] 从备份回滚失败 ({backupPath} -> {fullTarget}): {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static string? ReadString(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static long ReadInt64(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : 0L;

    private static bool ReadBool(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.True;
}

/// <summary>持久化记录的自替换故障原因，供下次启动展示可见提示后一次性消费。</summary>
internal sealed record UpdateFailureNotice(
    string ErrorCode,
    string? Detail,
    DateTimeOffset OccurredAtUtc);

/// <summary>将启动时消费到的上次更新故障一次性发布到岛体仲裁器。</summary>
internal sealed class UpdateFailureNoticeProvider : IIslandProvider
{
    public const string ProviderKey = "update-notice";

    private readonly UpdateFailureNotice _notice;

    public UpdateFailureNoticeProvider(UpdateFailureNotice notice)
    {
        _notice = notice;
    }

    public string Id => ProviderKey;

    public event Action<IslandActivity?>? ActivityChanged;

    public Task StartAsync() => Task.CompletedTask;

    public void Stop() => ActivityChanged?.Invoke(null);

    public void Publish() => ActivityChanged?.Invoke(UpdateService.BuildUpdateFailureActivity(_notice));
}
