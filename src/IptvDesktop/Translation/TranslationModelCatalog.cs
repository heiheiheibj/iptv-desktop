using System.Text.Json;
using IptvDesktop.Config;

namespace IptvDesktop.Translation;

internal static class TranslationModelCatalog
{
    public static async Task<string[]> FetchAsync(SubtitleOptions.TranslationOptions options,
        CancellationToken cancellationToken, HttpMessageHandler? handler = null)
    {
        var api = new TranslationApi(options);
        var protocol = TranslationProtocol.Resolve(options);
        using var client = TranslationApi.CreateClient(handler);
        client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 2, 60)));
        var models = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            using var request = api.ListModels(cursor);
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var hint = status switch
                {
                    401 or 403 => "请检查 API Key 和模型列表权限",
                    404 or 405 => "请检查服务地址与协议，或手动输入模型名",
                    429 => "请求过于频繁，请稍后重试",
                    _ => "请检查服务地址、协议和密钥"
                };
                throw new InvalidDataException($"刷新失败（HTTP {status}），{hint}。");
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (!root.TryGetProperty("data", out var entries) && !root.TryGetProperty("models", out entries)) ||
                entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("无法识别模型列表，请检查协议或手动填写模型名。");

            foreach (var item in entries.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = TranslationApi.Text(item, "id");
                if (name.Length == 0) name = TranslationApi.Text(item, "name");
                if (name.Length == 0) name = TranslationApi.Text(item, "model");
                if (protocol == TranslationProtocol.Gemini)
                {
                    if (item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                        methods.ValueKind == JsonValueKind.Array &&
                        !methods.EnumerateArray().Any(m => m.ValueEquals("generateContent"))) continue;
                    name = TranslationApi.GeminiName(name);
                }
                if (!string.IsNullOrWhiteSpace(name)) models.Add(name.Trim());
            }

            cursor = protocol switch
            {
                TranslationProtocol.Ollama => null,
                TranslationProtocol.Gemini => TranslationApi.Text(root, "nextPageToken"),
                _ when root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True
                    => TranslationApi.Text(root, "last_id"),
                _ => null
            };
        } while (!string.IsNullOrEmpty(cursor) && visited.Add(cursor) && visited.Count < 100);

        return models.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
