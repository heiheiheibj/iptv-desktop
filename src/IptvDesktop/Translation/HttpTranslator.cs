using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IptvDesktop.Config;
using IptvDesktop.Services;

namespace IptvDesktop.Translation;

/// <summary>
/// Configurable OpenAI-compatible HTTP Chat Completions translator.
/// Reads Endpoint, ApiKey, Model and TimeoutSeconds from <see cref="SubtitleOptions.TranslationOptions"/>,
/// preserves a 1-sentence weak reference context for pronoun resolution, and never throws on network errors.
/// </summary>
public sealed class HttpTranslator : ITranslator, IDisposable
{
    public const string SystemPrompt =
        "你是一个实时字幕翻译器。\n\n" +
        "请将输入的英文翻译为自然、准确的简体中文。\n\n" +
        "要求：\n" +
        "1. 只输出简体中文译文。\n" +
        "2. 不输出英文原文。\n" +
        "3. 不添加解释、注释和翻译说明。\n" +
        "4. 保留原文中的人名、地名、数字和专有名词。\n" +
        "5. 使用适合视频字幕的简洁表达。\n" +
        "6. 不要擅自补充原文没有的信息。\n" +
        "7. 如果输入不是有效英文语句，返回空字符串。";

    public static string BuildSystemPrompt(string? sourceLanguage) =>
        SubtitleOptions.NormalizeLanguage(sourceLanguage) switch
        {
            "ja" =>
                "你是一个实时字幕翻译器。\n\n" +
                "请将输入的日文翻译为自然、准确的简体中文。\n\n" +
                "要求：\n" +
                "1. 只输出简体中文译文。\n" +
                "2. 不输出日文原文。\n" +
                "3. 不添加解释、注释和翻译说明。\n" +
                "4. 保留原文中的人名、地名、数字和专有名词。\n" +
                "5. 使用适合视频字幕的简洁表达。\n" +
                "6. 不要擅自补充原文没有的信息。\n" +
                "7. 如果输入不是有效日文语句，返回空字符串。",
            "ko" =>
                "你是一个实时字幕翻译器。\n\n" +
                "请将输入的韩文翻译为自然、准确的简体中文。\n\n" +
                "要求：\n" +
                "1. 只输出简体中文译文。\n" +
                "2. 不输出韩文原文。\n" +
                "3. 不添加解释、注释和翻译说明。\n" +
                "4. 保留原文中的人名、地名、数字和专有名词。\n" +
                "5. 使用适合视频字幕的简洁表达。\n" +
                "6. 不要擅自补充原文没有的信息。\n" +
                "7. 如果输入不是有效韩文语句，返回空字符串。",
            _ => SystemPrompt
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SubtitleOptions.TranslationOptions _options;
    private readonly Func<string> _getSourceLanguage;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly object _contextGate = new();

    private string? _lastSource;
    private string? _lastChinese;
    private bool _loggedMissingConfig;
    private volatile bool _disposed;

    public HttpTranslator(
        SubtitleOptions.TranslationOptions options,
        HttpMessageHandler? handler = null,
        Func<string>? getSourceLanguage = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _getSourceLanguage = getSourceLanguage ?? (() => "en");
        if (handler is not null)
        {
            _httpClient = new HttpClient(handler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = new HttpClient();
            _ownsHttpClient = true;
        }
    }

    public void ClearContext()
    {
        lock (_contextGate)
        {
            _lastSource = null;
            _lastChinese = null;
        }
    }

    /// <summary>
    /// Pre-warms local Ollama model into memory while Whisper loads, eliminating the ~4s cold-start penalty on the first subtitle.
    /// Safe no-op for unconfigured or non-localhost endpoints.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(_options.Endpoint) || string.IsNullOrWhiteSpace(_options.Model))
            return;

        var endpoint = ResolveChatCompletionsUrl(_options.Endpoint);
        if (!IsLocalhostUrl(endpoint))
            return;

        try
        {
            var payload = new ChatCompletionRequest
            {
                Model = _options.Model.Trim(),
                Temperature = 0.0,
                MaxTokens = 1,
                KeepAlive = "15m",
                Messages = new[] { new ChatMessage("user", "Hi") }
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Min(15, _options.TimeoutSeconds + 5)));
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                AppLog.Info($"[Translate] 本地模型预热完成：{_options.Model}");
        }
        catch
        {
            // 预热失败不影响后续正常字幕流程
        }
    }

    public async Task<string> TranslateAsync(string englishText, CancellationToken cancellationToken)
    {
        if (_disposed || string.IsNullOrWhiteSpace(englishText))
            return string.Empty;

        var endpoint = ResolveChatCompletionsUrl(_options.Endpoint);
        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrWhiteSpace(_options.Model))
        {
            if (!_loggedMissingConfig)
            {
                _loggedMissingConfig = true;
                AppLog.Warn("[Translate] HTTP 翻译未配置 Endpoint 或 Model，将跳过翻译输出");
            }
            return string.Empty;
        }

        string sourceLang = _getSourceLanguage();
        string systemPrompt = BuildSystemPrompt(sourceLang);
        string userPrompt = BuildUserPrompt(englishText.Trim(), sourceLang);
        var payload = new ChatCompletionRequest
        {
            Model = _options.Model.Trim(),
            Temperature = 0.2,
            MaxTokens = 160,
            KeepAlive = IsLocalhostUrl(endpoint) ? "15m" : null,
            Messages = new[]
            {
                new ChatMessage("system", systemPrompt),
                new ChatMessage("user", userPrompt)
            }
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        try
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());

            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                AppLog.Warn($"[Translate] HTTP {(int)response.StatusCode}: {Truncate(body, 200)}");
                return string.Empty;
            }

            var translated = ExtractContent(body);
            if (string.IsNullOrWhiteSpace(translated))
                return string.Empty;

            translated = translated.Trim();
            lock (_contextGate)
            {
                _lastSource = englishText.Trim();
                _lastChinese = translated;
            }
            return translated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            AppLog.Warn($"[Translate] 请求超时（>{_options.TimeoutSeconds}s），已丢弃本句");
            return string.Empty;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 请求失败（已忽略）：{ex.Message}");
            return string.Empty;
        }
    }

    private string BuildUserPrompt(string currentText, string sourceLanguage)
    {
        string? prevSource;
        string? prevZh;
        lock (_contextGate)
        {
            prevSource = _lastSource;
            prevZh = _lastChinese;
        }

        if (string.IsNullOrEmpty(prevSource) || string.IsNullOrEmpty(prevZh))
            return currentText;

        var langLabel = SubtitleOptions.GetLanguageDisplayName(sourceLanguage);
        return $"前文参考（仅用于理解代词指代，严禁把前文内容合并输出到当前译文中）：\n" +
               $"上一句{langLabel}：{prevSource}\n" +
               $"上一句中文：{prevZh}\n\n" +
               $"当前需要翻译的{langLabel}：\n{currentText}";
    }

    public static string ResolveChatCompletionsUrl(string? rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return string.Empty;

        var trimmed = rawEndpoint.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.Query))
        {
            return trimmed;
        }

        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed.TrimEnd('/') + "/chat/completions";

        if (string.IsNullOrEmpty(path))
            return trimmed.TrimEnd('/') + "/v1/chat/completions";

        return trimmed;
    }

    private static string ExtractContent(string responseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return string.Empty;

            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] JSON 解析失败：{ex.Message}");
        }
        return string.Empty;
    }

    private static bool IsLocalhostUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private sealed class ChatCompletionRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }

        [JsonPropertyName("max_tokens")]
        public int? MaxTokens { get; set; }

        [JsonPropertyName("keep_alive")]
        public string? KeepAlive { get; set; }

        [JsonPropertyName("messages")]
        public ChatMessage[] Messages { get; set; } = Array.Empty<ChatMessage>();
    }

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);
}
