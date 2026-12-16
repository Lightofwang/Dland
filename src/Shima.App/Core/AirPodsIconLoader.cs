using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shima.Core;

internal sealed record AirPodsIconLoadResult(
    bool Changed,
    bool RevertedToDefault,
    string? ActivePath,
    string? LeftPathData,
    string? RightPathData,
    string? CasePathData);

/// <summary>
/// 自定义 AirPods 图标 JSON 热加载器（纯数据解析，不依赖 WPF UI 线程）。
/// 负责按候选路径优先级与修改时间选出最新配置，安全提取 SVG path data，
/// 并仅在 JSON 解析成功后更新缓存，确保瞬态写锁或截断写盘后可自动重试恢复。
/// </summary>
internal sealed class AirPodsIconLoader
{
    /// <summary>自定义图标 JSON 读取上限（4 MB），防止异常超大文件导致内存飙升。</summary>
    internal const int MaxJsonFileBytes = 4 * 1024 * 1024;

    private static readonly Regex SvgPathAttrRegex = new(
        @"(?<![\w-])d\s*=\s*(?:""([^""]+)""|'([^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly Lock _gate = new();
    private string? _lastPath;
    private DateTime _lastMtimeUtc = DateTime.MinValue;

    /// <summary>
    /// 从原始字符串（完整 SVG 标签或纯 path data）中安全提取 path data。
    /// </summary>
    internal static string? TryExtractPathData(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();
        var match = SvgPathAttrRegex.Match(trimmed);
        if (match.Success)
        {
            var extracted = match.Groups[1].Success
                ? match.Groups[1].Value
                : match.Groups[2].Value;
            extracted = extracted.Trim();
            return string.IsNullOrWhiteSpace(extracted) ? null : extracted;
        }

        // 若包含 '<' 但未匹配到 d="..." / d='...'，说明是缺少 d 属性的标签片段，不可直接作为 path data
        if (trimmed.Contains('<')) return null;

        return trimmed;
    }

    /// <summary>
    /// 检查候选路径并在文件新增、切换、修改或全部删除时返回增量加载结果。
    /// </summary>
    internal AirPodsIconLoadResult TryReload(IReadOnlyList<string> candidatePaths)
    {
        ArgumentNullException.ThrowIfNull(candidatePaths);

        lock (_gate)
        {
            string? activePath = null;
            DateTime newestMtime = DateTime.MinValue;

            foreach (var candidate in candidatePaths)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (!File.Exists(candidate)) continue;

                var mtime = File.GetLastWriteTimeUtc(candidate);
                if (activePath is null || mtime > newestMtime)
                {
                    activePath = candidate;
                    newestMtime = mtime;
                }
            }

            if (activePath is null)
            {
                if (_lastPath is not null)
                {
                    _lastPath = null;
                    _lastMtimeUtc = DateTime.MinValue;
                    return new AirPodsIconLoadResult(
                        Changed: true,
                        RevertedToDefault: true,
                        ActivePath: null,
                        LeftPathData: null,
                        RightPathData: null,
                        CasePathData: null);
                }

                return new AirPodsIconLoadResult(
                    Changed: false,
                    RevertedToDefault: false,
                    ActivePath: null,
                    LeftPathData: null,
                    RightPathData: null,
                    CasePathData: null);
            }

            if (string.Equals(activePath, _lastPath, StringComparison.OrdinalIgnoreCase) &&
                newestMtime == _lastMtimeUtc)
            {
                return new AirPodsIconLoadResult(
                    Changed: false,
                    RevertedToDefault: false,
                    ActivePath: activePath,
                    LeftPathData: null,
                    RightPathData: null,
                    CasePathData: null);
            }

            try
            {
                var info = new FileInfo(activePath);
                if (info.Exists && info.Length > MaxJsonFileBytes)
                    return RejectOversized(activePath, info.Length);

                using var stream = new FileStream(
                    activePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.CanSeek && stream.Length > MaxJsonFileBytes)
                    return RejectOversized(activePath, stream.Length);

                using var reader = new StreamReader(stream);
                var json = reader.ReadToEnd();

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return new AirPodsIconLoadResult(false, false, activePath, null, null, null);
                }

                var left = TryReadSlot(root, "left");
                var right = TryReadSlot(root, "right");
                var caseData = TryReadSlot(root, "case");

                // 仅在文件读取与 JSON 解析全部成功后更新缓存状态
                _lastPath = activePath;
                _lastMtimeUtc = newestMtime;

                return new AirPodsIconLoadResult(
                    Changed: true,
                    RevertedToDefault: false,
                    ActivePath: activePath,
                    LeftPathData: left,
                    RightPathData: right,
                    CasePathData: caseData);
            }
            catch (Exception ex)
            {
                Diag.Log($"[AirPods] Custom icon load error ({activePath}): {ex.Message}");
                return new AirPodsIconLoadResult(
                    Changed: false,
                    RevertedToDefault: false,
                    ActivePath: activePath,
                    LeftPathData: null,
                    RightPathData: null,
                    CasePathData: null);
            }
        }
    }

    private static AirPodsIconLoadResult RejectOversized(string activePath, long byteLength)
    {
        Diag.Log($"[AirPods] Custom icon json exceeds {MaxJsonFileBytes} bytes ({Path.GetFileName(activePath)}: {byteLength} bytes)");
        return new AirPodsIconLoadResult(
            Changed: false,
            RevertedToDefault: false,
            ActivePath: activePath,
            LeftPathData: null,
            RightPathData: null,
            CasePathData: null);
    }

    private static string? TryReadSlot(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;

        return TryExtractPathData(prop.GetString());
    }
}
