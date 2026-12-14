using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IslandX.Core;

public enum FeedbackCategory
{
    Bug = 0,
    Feature = 1,
    Other = 2,
}

public enum FeedbackErrorKind
{
    None = 0,
    EmptyOrTooShort = 1,
    TooLong = 2,
    RateLimited = 3,
    NetworkError = 4,
    ServerError = 5,
}

public sealed record FeedbackSubmission(
    FeedbackCategory Category,
    string Message,
    string? Contact = null,
    bool IncludeEnvironment = true);

public sealed record FeedbackSubmitResult(
    bool Succeeded,
    FeedbackErrorKind ErrorKind,
    string? Detail = null,
    int RetryAfterSeconds = 0);

/// <summary>
/// 设置页「意见反馈」匿名提交服务：
/// 仅在用户主动点击提交时向 <see cref="DefaultEndpointUrl"/> 发送一次 HTTPS POST，
/// 由服务端通过 Cloudflare 原生邮件通道私密转发至开发者邮箱（客户端与公开仓库零硬编码收件地址）。
/// </summary>
public sealed class FeedbackService : IDisposable
{
    public const string DefaultEndpointUrl = "https://shima.miruku.tech/api/feedback";
    public const int MinMessageLength = 5;
    public const int MaxMessageLength = 3000;
    public const int MaxContactLength = 160;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _endpoint;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private bool _disposed;

    public FeedbackService(Uri? endpoint = null, HttpMessageHandler? handler = null)
    {
        var resolved = endpoint ?? new Uri(DefaultEndpointUrl, UriKind.Absolute);
        if (!resolved.IsAbsoluteUri || !string.Equals(resolved.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Feedback endpoint must be an absolute HTTPS URI.", nameof(endpoint));

        _endpoint = resolved;
        _http = handler is not null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
        _ownsHttp = true;
        _http.Timeout = RequestTimeout;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Shima/{ResolveAppVersion()}");
    }

    public static string ResolveAppVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.0.0";
    }

    /// <summary>
    /// 构造完全脱敏的运行环境摘要（仅含 Shima 版本、Windows 主版本与 CPU 架构，绝不含用户名/主机名/路径）。
    /// </summary>
    public static string BuildSafeEnvironmentSummary()
    {
        var osVer = Environment.OSVersion.Version;
        var winName = osVer.Major >= 10 && osVer.Build >= 22000
            ? "Windows 11"
            : osVer.Major >= 10
                ? "Windows 10"
                : $"Windows {osVer.Major}.{osVer.Minor}";
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant();
        return $"{winName} ({osVer.Major}.{osVer.Minor}.{osVer.Build}) · {arch}";
    }

    public static string BuildEnvironmentPreviewLabel()
        => $"Shima v{ResolveAppVersion()} · {BuildSafeEnvironmentSummary()}";

    public static string CategoryToApiValue(FeedbackCategory category) => category switch
    {
        FeedbackCategory.Bug => "bug",
        FeedbackCategory.Feature => "feature",
        _ => "other",
    };

    public async Task<FeedbackSubmitResult> SubmitAsync(
        FeedbackSubmission submission,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(submission);

        var message = (submission.Message ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        if (message.Length < MinMessageLength)
            return new FeedbackSubmitResult(false, FeedbackErrorKind.EmptyOrTooShort);
        if (message.Length > MaxMessageLength)
            return new FeedbackSubmitResult(false, FeedbackErrorKind.TooLong);

        var contact = string.IsNullOrWhiteSpace(submission.Contact)
            ? string.Empty
            : submission.Contact.Replace("\r", " ").Replace("\n", " ").Trim();
        if (contact.Length > MaxContactLength)
            contact = contact[..MaxContactLength];

        var payloadObj = new
        {
            category = CategoryToApiValue(submission.Category),
            message,
            contact,
            appVersion = submission.IncludeEnvironment ? ResolveAppVersion() : string.Empty,
            osInfo = submission.IncludeEnvironment ? BuildSafeEnvironmentSummary() : string.Empty,
            language = Loc.Current == UiLanguage.Zh ? "Zh" : "En",
        };

        var json = JsonSerializer.Serialize(payloadObj);
        using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = ParseRetryAfterSeconds(resp, body);
                return new FeedbackSubmitResult(false, FeedbackErrorKind.RateLimited, "rate_limited", retryAfter);
            }

            if (resp.StatusCode == HttpStatusCode.BadRequest || resp.StatusCode == HttpStatusCode.RequestEntityTooLarge)
            {
                var errCode = TryReadJsonString(body, "error");
                if (string.Equals(errCode, "message_too_short", StringComparison.OrdinalIgnoreCase))
                    return new FeedbackSubmitResult(false, FeedbackErrorKind.EmptyOrTooShort, errCode);
                if (string.Equals(errCode, "message_too_long", StringComparison.OrdinalIgnoreCase)
                    || resp.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                    return new FeedbackSubmitResult(false, FeedbackErrorKind.TooLong, errCode);
                return new FeedbackSubmitResult(false, FeedbackErrorKind.ServerError, errCode ?? $"HTTP {(int)resp.StatusCode}");
            }

            if (resp.IsSuccessStatusCode)
            {
                var ok = TryReadJsonBool(body, "ok");
                if (ok == true)
                    return new FeedbackSubmitResult(true, FeedbackErrorKind.None);
                return new FeedbackSubmitResult(false, FeedbackErrorKind.ServerError, "unexpected_response");
            }

            return new FeedbackSubmitResult(false, FeedbackErrorKind.ServerError, $"HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new FeedbackSubmitResult(false, FeedbackErrorKind.NetworkError, ex.GetType().Name);
        }
    }

    private static int ParseRetryAfterSeconds(HttpResponseMessage resp, string body)
    {
        if (resp.Headers.RetryAfter?.Delta is { } delta && delta.TotalSeconds >= 1)
            return Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), 5, 600);

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("retryAfterSeconds", out var prop) && prop.TryGetInt32(out var secs) && secs > 0)
                return Math.Clamp(secs, 5, 600);
        }
        catch
        {
            // ignore malformed JSON
        }

        return 60;
    }

    private static string? TryReadJsonString(string body, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(propertyName, out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static bool? TryReadJsonBool(string body, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(propertyName, out var prop)
                && (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
            {
                return prop.GetBoolean();
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }
}
