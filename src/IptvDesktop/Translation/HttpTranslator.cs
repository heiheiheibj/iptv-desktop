using System.Text;
using System.Text.Json;
using IptvDesktop.Config;
using IptvDesktop.Services;

namespace IptvDesktop.Translation;

/// <summary>
/// Configurable HTTP subtitle translator.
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
            "yue" =>
                "你是一个实时字幕翻译器。\n\n" +
                "请将输入的粤语（包含香港/广东口语及夹杂英文词汇）翻译为自然、流畅的简体中文普通话字幕。\n\n" +
                "要求：\n" +
                "1. 只输出简体中文普通话译文。\n" +
                "2. 将粤语方言助词与口语词（如「咗」「嘅」「哋」「唔」「喺」等）改写为自然的标准普通话表达。\n" +
                "3. 不添加解释、注释和翻译说明。\n" +
                "4. 保留原文中的人名、地名、数字和专有名词。\n" +
                "5. 使用适合视频字幕的简洁表达。\n" +
                "6. 不要擅自补充原文没有的信息。\n" +
                "7. 如果输入不是有效粤语或中文语句，返回空字符串。",
            _ => SystemPrompt
        };

    private readonly Func<SubtitleOptions.TranslationOptions> _getOptions;
    private readonly Func<string> _getSourceLanguage;
    private readonly HttpClient _httpClient;
    private readonly object _contextGate = new();

    private string? _lastSource;
    private string? _lastChinese;
    private bool _loggedMissingConfig;
    private volatile bool _disposed;

    public event Action<string>? TranslationFailed;
    public string? LastErrorMessage { get; private set; }

    public HttpTranslator(
        SubtitleOptions.TranslationOptions options,
        HttpMessageHandler? handler = null,
        Func<string>? getSourceLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _getOptions = () => options;
        _getSourceLanguage = getSourceLanguage ?? (() => "en");
        _httpClient = TranslationApi.CreateClient(handler);
    }

    internal HttpTranslator(SubtitleOptions options)
        : this(options.Translation, null, () => options.Speech.Language)
    {
        // 设置窗口保存时整体替换 Translation，每个请求始终读取同一组地址和密钥。
        _getOptions = () => options.Translation;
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
        var options = _getOptions();
        if (_disposed || !TranslationProtocol.IsLocalOllama(options) || string.IsNullOrWhiteSpace(options.Model))
            return;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Min(15, options.TimeoutSeconds + 5)));
            using var req = new TranslationApi(options).Translate(options, null, "Hi", false, warmup: true);
            using var resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                AppLog.Info($"[Translate] 本地模型预热完成：{options.Model}");
        }
        catch
        {
            // 预热失败不影响后续正常字幕流程
        }
    }

    public Task<string> TranslateAsync(string englishText, CancellationToken cancellationToken) =>
        TranslateAsync(englishText, isPartial: false, onStreamDelta: null, cancellationToken);

    public async Task<string> TranslateAsync(
        string englishText,
        bool isPartial,
        Action<string>? onStreamDelta,
        CancellationToken cancellationToken)
    {
        if (_disposed || string.IsNullOrWhiteSpace(englishText))
            return string.Empty;

        var options = _getOptions();
        if (string.IsNullOrWhiteSpace(options.Endpoint) || string.IsNullOrWhiteSpace(options.Model))
        {
            const string msg = "翻译未配置：请在顶部「翻译设置」填写服务地址和模型名";
            if (!_loggedMissingConfig)
            {
                _loggedMissingConfig = true;
                AppLog.Warn("[Translate] HTTP 翻译未配置 Endpoint 或 Model，将跳过翻译输出");
            }
            ReportFailure(msg);
            return string.Empty;
        }

        string sourceLang = _getSourceLanguage();
        string systemPrompt = BuildSystemPrompt(sourceLang);
        string userPrompt = BuildUserPrompt(englishText.Trim(), sourceLang);
        bool useStream = options.StreamOutput && onStreamDelta is not null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        try
        {
            var api = new TranslationApi(options);
            using var request = api.Translate(options, systemPrompt, userPrompt, useStream);
            var completionOption = useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            using var response = await _httpClient.SendAsync(request, completionOption, timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                AppLog.Warn($"[Translate] HTTP {status}");
                var userMsg = status switch
                {
                    401 or 403 => $"翻译鉴权失败（HTTP {status}）：请检查 API Key 是否正确",
                    404 => $"翻译接口或模型不存在（HTTP 404）：请确认模型「{options.Model.Trim()}」与 Endpoint 正确",
                    400 => "翻译请求被拒绝（HTTP 400），请检查协议、模型和参数",
                    429 => "翻译请求过于频繁或额度不足（HTTP 429）",
                    >= 500 => $"翻译服务端异常（HTTP {status}）：请检查翻译服务状态",
                    _ => $"翻译请求失败（HTTP {status}）"
                };
                ReportFailure(userMsg);
                return string.Empty;
            }

            string translated;
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (useStream && string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                translated = await ReadSseStreamAsync(api, response.Content, onStreamDelta!, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                translated = api.ReadText(doc.RootElement, stream: false);
            }

            timeoutCts.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(translated))
            {
                ReportFailure("翻译接口未返回译文，请检查协议、所选模型和输出上限。");
                return string.Empty;
            }
            LastErrorMessage = null;
            translated = translated.Trim();
            if (!isPartial)
            {
                lock (_contextGate)
                {
                    _lastSource = englishText.Trim();
                    _lastChinese = translated;
                }
            }
            return translated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            AppLog.Warn($"[Translate] 请求超时（>{options.TimeoutSeconds}s），已丢弃本句");
            ReportFailure($"翻译请求超时（>{options.TimeoutSeconds}s）：模型响应过慢或服务负载过高");
            return string.Empty;
        }
        catch (HttpRequestException)
        {
            ReportFailure("无法连接翻译服务，请检查服务地址及网络连接。");
        }
        catch (InvalidDataException ex)
        {
            ReportFailure(ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            ReportFailure("翻译响应解析失败，请检查所选协议。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 请求失败（{ex.GetType().Name}）");
            ReportFailure("翻译请求失败，请检查服务地址、密钥及模型名。");
        }
        return string.Empty;
    }

    private static async Task<string> ReadSseStreamAsync(
        TranslationApi api,
        HttpContent content,
        Action<string> onStreamDelta,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sb = new StringBuilder();
        var lastEmitTick = Environment.TickCount64;

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;

            string delta;
            try
            {
                using var frame = JsonDocument.Parse(data);
                delta = api.ReadText(frame.RootElement, stream: true);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                continue; // 忽略心跳或单个损坏的帧。
            }
            if (string.IsNullOrEmpty(delta))
                continue;

            sb.Append(delta);
            var now = Environment.TickCount64;
            if (now - lastEmitTick >= 60 || delta.Contains('\n'))
            {
                lastEmitTick = now;
                var current = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(current))
                    onStreamDelta(current);
            }
        }

        return sb.ToString();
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
        if (!Uri.TryCreate(rawEndpoint?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return rawEndpoint?.Trim() ?? string.Empty;
        return new TranslationApi(new SubtitleOptions.TranslationOptions { Endpoint = uri.AbsoluteUri })
            .TranslationUrl("", false).AbsoluteUri;
    }

    private void ReportFailure(string userMessage)
    {
        LastErrorMessage = userMessage;
        TranslationFailed?.Invoke(userMessage);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _httpClient.Dispose();
    }
}
