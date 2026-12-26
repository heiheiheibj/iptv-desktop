using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IptvDesktop.Config;
using static IptvDesktop.Config.TranslationProtocol;

namespace IptvDesktop.Translation;

/// <summary>模型发现和翻译共用同一套服务地址、协议及认证规则。</summary>
internal sealed class TranslationApi
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _protocol;
    private readonly string _key;
    private readonly Uri _baseUri;
    private readonly string _prefix;
    private readonly string _query;

    public TranslationApi(SubtitleOptions.TranslationOptions options)
    {
        _protocol = Resolve(options);
        _key = options.ApiKey?.Trim() ?? "";
        if (!Uri.TryCreate(options.Endpoint?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("请填写有效的 http:// 或 https:// 服务地址。");

        _baseUri = uri;
        _query = string.Join('&', uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("alt=", StringComparison.OrdinalIgnoreCase)));
        var path = uri.AbsolutePath.TrimEnd('/');
        var hasExplicitPath = path.Length > 0 && !path.Equals("/api/tags", StringComparison.OrdinalIgnoreCase);
        int modelStart = path.LastIndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (modelStart >= 0 && (path.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase) ||
                                path.EndsWith(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)))
            path = path[..modelStart];
        else
        {
            foreach (var suffix in new[] { "/chat/completions", "/responses", "/messages", "/models", "/api/tags" })
            {
                if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                path = path[..^suffix.Length];
                break;
            }
        }

        _prefix = hasExplicitPath ? path : _protocol == Gemini ? "/v1beta" : "/v1";
    }

    public static HttpClient CreateClient(HttpMessageHandler? handler) => handler is not null
        ? new HttpClient(handler, disposeHandler: false)
        : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private Uri Address(string path, string? query = null) =>
        new UriBuilder(_baseUri)
        {
            Path = path,
            Query = string.IsNullOrEmpty(query) ? _query : _query.Length == 0 ? query : $"{_query}&{query}"
        }.Uri;

    private HttpRequestMessage Request(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        if (_protocol == Claude)
            request.Headers.Add("anthropic-version", "2023-06-01");
        if (_key.Length > 0)
        {
            if (_protocol == Claude)
                request.Headers.Add("x-api-key", _key);
            else if (_protocol == Gemini)
                request.Headers.Add("x-goog-api-key", _key);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        }
        return request;
    }

    public HttpRequestMessage ListModels(string? cursor)
    {
        if (_protocol == Ollama)
        {
            var root = _prefix.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? _prefix[..^3] : _prefix;
            return Request(HttpMethod.Get, Address(root + "/api/tags"));
        }
        var param = _protocol switch { Gemini => "pageToken", Claude => "after_id", _ => "after" };
        var page = cursor == null ? null : $"{param}={Uri.EscapeDataString(cursor)}";
        return Request(HttpMethod.Get, Address(_prefix + "/models", page));
    }

    public Uri TranslationUrl(string model, bool stream)
    {
        var path = _protocol switch
        {
            Responses => "/responses",
            Claude => "/messages",
            Gemini => "/models/" + Uri.EscapeDataString(GeminiName(model)) +
                      (stream ? ":streamGenerateContent" : ":generateContent"),
            _ => "/chat/completions"
        };
        return Address(_prefix + path, _protocol == Gemini && stream ? "alt=sse" : null);
    }

    public static string GeminiName(string name) =>
        name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name[7..] : name;

    public HttpRequestMessage Translate(SubtitleOptions.TranslationOptions options, string? system,
        string input, bool stream, bool warmup = false)
    {
        var model = options.Model.Trim();
        var temperature = warmup ? 0.0 : Math.Clamp(options.Temperature, 0, 1);
        var tokens = warmup ? 1 : Math.Clamp(options.MaxTokens, 32, 1024);
        var user = new { role = "user", content = input };
        bool? streaming = stream ? true : null;
        var officialChat = _protocol == Chat && _baseUri.Host == "api.openai.com";
        object payload = _protocol switch
        {
            Claude => new { model, system, messages = new[] { user }, max_tokens = tokens, temperature, stream = streaming },
            Gemini => new
            {
                systemInstruction = new { parts = new[] { new { text = system } } },
                contents = new[] { new { role = "user", parts = new[] { new { text = input } } } },
                generationConfig = new { temperature, maxOutputTokens = tokens }
            },
            Responses => new
            {
                model, instructions = system, input, max_output_tokens = tokens, stream = streaming, store = false,
                temperature = SamplingTemperature(model, temperature)
            },
            _ => new
            {
                model,
                messages = system == null ? new[] { user } : new[] { new { role = "system", content = system }, user },
                temperature = SamplingTemperature(model, temperature),
                max_tokens = officialChat ? (int?)null : tokens,
                max_completion_tokens = officialChat ? tokens : (int?)null,
                keep_alive = _protocol == Ollama ? "15m" : null,
                stream = streaming
            }
        };
        var request = Request(HttpMethod.Post, TranslationUrl(model, stream));
        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        return request;
    }

    private static double? SamplingTemperature(string model, double value) =>
        model.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase) ||
        model is ['o', >= '1' and <= '9', ..] ? null : value;

    public string ReadText(JsonElement root, bool stream)
    {
        var type = Text(root, "type");
        if (type is "error" or "response.failed" or "response.incomplete" ||
            (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object))
            throw new InvalidDataException("翻译服务返回错误，请检查协议、模型和额度。");

        switch (_protocol)
        {
            case Responses:
                if (stream) return type == "response.output_text.delta" ? Text(root, "delta") : "";
                if (root.TryGetProperty("output_text", out var direct)) return direct.GetString() ?? "";
                return string.Concat(root.GetProperty("output").EnumerateArray()
                    .Where(x => Text(x, "type") == "message")
                    .SelectMany(x => x.GetProperty("content").EnumerateArray())
                    .Where(x => Text(x, "type") == "output_text").Select(x => Text(x, "text")));
            case Claude:
                if (stream)
                    return type == "content_block_delta" && root.TryGetProperty("delta", out var delta)
                        && Text(delta, "type") == "text_delta" ? Text(delta, "text") : "";
                return string.Concat(root.GetProperty("content").EnumerateArray()
                    .Where(x => Text(x, "type") == "text").Select(x => Text(x, "text")));
            case Gemini:
                if (stream && !root.TryGetProperty("candidates", out _)) return "";
                var candidates = root.GetProperty("candidates");
                if (candidates.GetArrayLength() == 0 || !candidates[0].TryGetProperty("content", out var content)
                    || !content.TryGetProperty("parts", out var parts)) return "";
                return string.Concat(parts.EnumerateArray()
                    .Where(x => !x.TryGetProperty("thought", out var flag) || flag.ValueKind != JsonValueKind.True)
                    .Select(x => Text(x, "text")));
            default:
                var choices = root.GetProperty("choices");
                if (choices.GetArrayLength() == 0) return "";
                var message = stream && choices[0].TryGetProperty("delta", out var chunk)
                    ? chunk : choices[0].GetProperty("message");
                return Text(message, "content");
        }
    }

    internal static string Text(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
}
