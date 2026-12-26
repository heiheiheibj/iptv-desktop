using System.Net;
using System.Text;
using System.Text.Json;
using IptvDesktop.Config;
using IptvDesktop.Translation;
using static IptvDesktop.Config.TranslationProtocol;
using Options = IptvDesktop.Config.SubtitleOptions.TranslationOptions;

namespace IptvDesktop.Tests.Subtitle;

public class TranslationProtocolTests
{
    internal sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Content != null) LastBody = await request.Content.ReadAsStringAsync(token);
            return respond(request);
        }
    }

    internal static HttpResponseMessage Reply(string json, bool stream = false) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, stream ? "text/event-stream" : "application/json")
        };

    [Theory]
    [InlineData(Chat, "/v1", "/v1/models", "Authorization", "Bearer test", "data")]
    [InlineData(Chat, "/chat/completions", "/models", "Authorization", "Bearer test", "data")]
    [InlineData(Responses, "/proxy/v3/responses", "/proxy/v3/models", "Authorization", "Bearer test", "data")]
    [InlineData(Claude, "/gateway/v1/messages", "/gateway/v1/models", "x-api-key", "test", "data")]
    [InlineData(Gemini, "/v1beta/models/old:generateContent", "/v1beta/models", "x-goog-api-key", "test", "models")]
    [InlineData(Ollama, "/v1/chat/completions", "/api/tags", "Authorization", "Bearer test", "models")]
    public async Task ListsModels_UsingSelectedAuthenticationAndBasePath(string protocol, string path,
        string expected, string keyHeader, string value, string field)
    {
        var options = new Options { Protocol = protocol, Endpoint = "https://provider.example" + path, ApiKey = "test" };
        using var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(expected, request.RequestUri!.PathAndQuery);
            Assert.Equal(value, request.Headers.GetValues(keyHeader).Single());
            if (protocol == Claude) Assert.True(request.Headers.Contains("anthropic-version"));
            if (keyHeader != "Authorization") Assert.Null(request.Headers.Authorization);
            var name = protocol == Gemini ? "models/alpha" : "alpha";
            var prop = field == "data" ? "id" : "name";
            return Reply($$"""{"{{field}}":[{"{{prop}}":"{{name}}"},{"{{prop}}":"{{name}}"},{"{{prop}}":" "},{}]}""");
        });
        Assert.Equal(["alpha"], await TranslationModelCatalog.FetchAsync(options, default, handler));
    }

    [Theory]
    [InlineData(Gemini, "pageToken")]
    [InlineData(Claude, "after_id")]
    [InlineData(Chat, "after")]
    public async Task PaginatesOncePerCursor_AndFiltersEmbeddingOnlyModels(string protocol, string parameter)
    {
        var options = new Options { Protocol = protocol, Endpoint = "https://proxy.example/v1?region=us" };
        int count = 0;
        using var handler = new Handler(request =>
        {
            Assert.Equal(++count == 1 ? "?region=us" : $"?region=us&{parameter}=p%2F2", request.RequestUri!.Query);
            if (protocol == Gemini)
                return Reply(count == 1
                    ? """{"models":[{"name":"models/b"},{"name":"models/embed","supportedGenerationMethods":["embedContent"]}],"nextPageToken":"p/2"}"""
                    : """{"models":[{"name":"models/a","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"p/2"}""");
            return Reply(count == 1
                ? """{"data":[{"id":"b"}],"has_more":true,"last_id":"p/2"}"""
                : """{"data":[{"id":"a"}],"has_more":false}""");
        });
        Assert.Equal(["a", "b"], await TranslationModelCatalog.FetchAsync(options, default, handler));
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(Chat, "/v1/chat/completions", "messages", """{"choices":[{"message":{"content":"你好"}}]}""")]
    [InlineData(Ollama, "/v1/chat/completions", "messages", """{"choices":[{"message":{"content":"你好"}}]}""")]
    [InlineData(Responses, "/v1/responses", "input", """{"output":[{"type":"reasoning"},{"type":"message","content":[{"type":"output_text","text":"你好"}]}]}""")]
    [InlineData(Claude, "/v1/messages", "system", """{"content":[{"type":"thinking","text":"忽略"},{"type":"text","text":"你好"}]}""")]
    [InlineData(Gemini, "/v1beta/models/test-model:generateContent", "contents", """{"candidates":[{"content":{"parts":[{"thought":true,"text":"忽略"},{"text":"你好"}]}}]}""")]
    public async Task Translates_UsingMatchingRequestAndResponse(string protocol, string path, string property, string body)
    {
        var options = new Options { Protocol = protocol, Endpoint = "https://provider.example", Model = "test-model", ApiKey = "test" };
        string? sentPath = null;
        using var handler = new Handler(request =>
        {
            sentPath = request.RequestUri!.PathAndQuery;
            return Reply(body);
        });
        using var translator = new HttpTranslator(options, handler);
        Assert.Equal("你好", await translator.TranslateAsync("Hello", default));
        Assert.Equal(path, sentPath);
        var sentBody = handler.LastBody;
        using var payload = JsonDocument.Parse(sentBody!);
        Assert.True(payload.RootElement.TryGetProperty(property, out _));
        Assert.Equal(protocol == Ollama, payload.RootElement.TryGetProperty("keep_alive", out _));
        Assert.Contains("Hello", sentBody);
        Assert.DoesNotContain("Bearer", sentBody);
    }

    [Theory]
    [InlineData(Chat, """{"choices":[{"delta":{"content":"你好"}}]}""")]
    [InlineData(Ollama, """{"choices":[{"delta":{"content":"你好"}}]}""")]
    [InlineData(Claude, """{"type":"content_block_delta","delta":{"type":"text_delta","text":"你好"}}""")]
    [InlineData(Responses, """{"type":"response.output_text.delta","delta":"你好"}""")]
    [InlineData(Gemini, """{"candidates":[{"content":{"parts":[{"text":"你好"}]}}]}""")]
    public async Task Streaming_AccumulatesDeltas(string protocol, string frame)
    {
        var options = new Options { Protocol = protocol, Endpoint = "https://provider.example", Model = "test", StreamOutput = true };
        string? url = null;
        using var handler = new Handler(request =>
        {
            url = request.RequestUri!.PathAndQuery;
            return Reply($"data: {frame}\n\ndata: {frame}\n\ndata: [DONE]\n\n", true);
        });
        using var translator = new HttpTranslator(options, handler);
        Assert.Equal("你好你好", await translator.TranslateAsync("Hello", false, _ => { }, default));
        if (protocol == Gemini) Assert.Equal("/v1beta/models/test:streamGenerateContent?alt=sse", url);
    }

    [Fact]
    public async Task Errors_DoNotExposeKeysOrServerResponse_AndCancellationPropagates()
    {
        var options = new Options { Protocol = Chat, Endpoint = "https://provider.example", ApiKey = "secret" };
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("secret") });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => TranslationModelCatalog.FetchAsync(options, default, handler));
        Assert.Contains("401", error.Message);
        Assert.DoesNotContain("secret", error.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TranslationModelCatalog.FetchAsync(options, new(true), handler));
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434", Ollama)]
    [InlineData("http://localhost:8000/v1", Chat)]
    [InlineData("https://provider.example/v1/chat/completions", Chat)]
    public void LegacyConfig_PreservesExistingEndpointAndModel(string url, string protocol)
    {
        var options = new SubtitleOptions { SchemaVersion = 2, Translation = new() { Endpoint = url, Model = "custom" } };
        Assert.True(SubtitleOptions.MigrateFromTemplate(options, new SubtitleOptions()));
        Assert.Equal(url, options.Translation.Endpoint);
        Assert.Equal("custom", options.Translation.Model);
        Assert.Equal(protocol, options.Translation.Protocol);
        options.Translation.Protocol = Claude;
        Assert.False(IsLocalOllama(options.Translation));
    }

    [Fact]
    public void OllamaNormalize_FillsLocalEndpointAndHyMt3Model()
    {
        var options = new SubtitleOptions
        {
            Translation = new() { Protocol = Ollama }
        };

        options.Normalize();

        Assert.Equal("http://127.0.0.1:11434", options.Translation.Endpoint);
        Assert.Equal("hy-mt3:latest", options.Translation.Model);
    }
}
