using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>
/// EPG Flask API 的只读客户端。Key 为空不发请求；401 熔断；429 按 Retry-After 退避。
/// Key 从 AppSettings 读取，支持历史明文配置迁移与 DPAPI 密文。
/// </summary>
public sealed class EpgApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _http;
    private readonly Func<bool> _isOnline;
    private readonly Func<AppSettings> _settingsProvider;
    private string? _activeKey;
    private bool _unauthorized;
    private DateTimeOffset _retryAfterUtc = DateTimeOffset.MinValue;

    /// <summary>最近一次请求失败的明确原因，供界面区分 Key 问题与服务端故障。</summary>
    public string? LastError { get; private set; }

    public EpgApiClient(HttpClient http, Func<bool> isOnline, Func<AppSettings> settingsProvider)
    {
        _http = http;
        _isOnline = isOnline;
        _settingsProvider = settingsProvider;
    }

    /// <summary>Key 被用户修改后调用，清除旧的 401/429 状态。</summary>
    public void ResetAuthState()
    {
        _unauthorized = false;
        _retryAfterUtc = DateTimeOffset.MinValue;
        _activeKey = null;
    }

    public bool IsCircuitOpen => _unauthorized || DateTimeOffset.UtcNow < _retryAfterUtc;

    public async Task<T?> GetAsync<T>(
        string path,
        IReadOnlyDictionary<string, string>? query = null,
        CancellationToken cancellationToken = default) where T : class
    {
        var settings = _settingsProvider();
        if (!settings.EpgApiEnabled || !_isOnline())
        {
            LastError = "EPG API 未启用或当前离线";
            return null;
        }

        var rawKey = SecretProtector.UnprotectEpg(settings.EpgApiKey);
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            LastError = "未配置 EPG API Key";
            return null;
        }

        if (!string.Equals(rawKey, _activeKey, StringComparison.Ordinal))
        {
            _activeKey = rawKey;
            ResetAuthState();
            _activeKey = rawKey;
        }
        if (_unauthorized || DateTimeOffset.UtcNow < _retryAfterUtc)
        {
            LastError = _unauthorized ? "EPG API Key 无效或已过期（401）" : "EPG API 请求过于频繁，已临时限流（429）";
            return null;
        }

        var baseUrl = string.IsNullOrWhiteSpace(settings.EpgApiBaseUrl)
            ? "https://iptvepg.8x86.com"
            : settings.EpgApiBaseUrl.TrimEnd('/');
        var url = baseUrl + "/" + path.TrimStart('/');
        if (query is { Count: > 0 })
        {
            var parts = query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value));
            url += "?" + string.Join("&", parts);
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            LastError = "EPG API 地址配置无效";
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("X-API-Key", rawKey);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _unauthorized = true;
                LastError = "EPG API Key 无效或已过期（401）";
                return null;
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var seconds = ParseRetryAfter(response);
                _retryAfterUtc = DateTimeOffset.UtcNow.AddSeconds(seconds);
                LastError = $"EPG API 请求过于频繁，{seconds} 秒后重试（429）";
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                LastError = $"EPG 服务端返回 HTTP {(int)response.StatusCode}（服务端故障或维护中）";
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            LastError = result is null ? "EPG 服务端返回数据格式异常" : null;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = $"连接 EPG 服务端失败：{ex.Message}";
            return null;
        }
    }

    private static int ParseRetryAfter(HttpResponseMessage response)
    {
        var value = response.Headers.RetryAfter?.Delta?.TotalSeconds
                    ?? response.Headers.RetryAfter?.Date?.Subtract(DateTimeOffset.UtcNow).TotalSeconds;
        if (value is > 0)
            return (int)Math.Min(value.Value, 3600);
        foreach (var header in response.Headers)
        {
            if (!header.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase))
                continue;
            var raw = header.Value.FirstOrDefault();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                return Math.Min(seconds, 3600);
        }
        return 60;
    }
}
