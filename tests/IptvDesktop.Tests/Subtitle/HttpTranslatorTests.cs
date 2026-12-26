using System.Net;
using System.Text;
using IptvDesktop.Config;
using IptvDesktop.Translation;

namespace IptvDesktop.Tests.Subtitle;

public class HttpTranslatorTests
{
    private sealed class CapturingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        public List<(string? AuthScheme, string? AuthParam, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            Requests.Add((request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter, body));
            return await responder(request, cancellationToken);
        }
    }

    [Fact]
    public async Task TranslateAsync_SendsBearerApiKey_AndParsesNonStreamingJson()
    {
        var handler = new CapturingHandler((_, _) =>
        {
            var json = """{"choices":[{"message":{"content":"  今天天气很好。  "}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var translator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "https://api.example.com/v1/chat/completions",
            ApiKey = "sk-secret-key",
            Model = "gpt-test",
            StreamOutput = false,
            TimeoutSeconds = 5
        }, handler);

        var result = await translator.TranslateAsync("The weather is great today.", CancellationToken.None);

        Assert.Equal("今天天气很好。", result);
        Assert.Null(translator.LastErrorMessage);
        Assert.Single(handler.Requests);
        Assert.Equal("Bearer", handler.Requests[0].AuthScheme);
        Assert.Equal("sk-secret-key", handler.Requests[0].AuthParam);
    }

    [Fact]
    public async Task TranslateAsync_SseStreamSkipsMalformedFrames_AndAccumulatesValidDeltas()
    {
        const string sse =
            "data: {broken-json\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\n" +
            "data: {\"choices\":[]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"\\n世界\"}}]}\n\n" +
            "data: [DONE]\n\n";

        var handler = new CapturingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        }));

        using var translator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "http://127.0.0.1:11434/v1/chat/completions",
            Model = "hy-mt3",
            StreamOutput = true,
            TimeoutSeconds = 5
        }, handler);

        var deltas = new List<string>();
        var result = await translator.TranslateAsync("Hello world", isPartial: false, deltas.Add, CancellationToken.None);

        Assert.Contains("你好", result);
        Assert.Contains("世界", result);
        Assert.Null(handler.Requests[0].AuthScheme); // Blank ApiKey must not send Authorization header
        Assert.NotEmpty(deltas);
    }

    [Fact]
    public async Task TranslateAsync_ClassifiesErrors_AndClearsLastErrorOnRecovery()
    {
        var errors = new List<string>();

        using var missingConfig = new HttpTranslator(new SubtitleOptions.TranslationOptions());
        missingConfig.TranslationFailed += errors.Add;
        Assert.Equal(string.Empty, await missingConfig.TranslateAsync("Hello", CancellationToken.None));
        Assert.Contains("翻译未配置", errors[^1]);

        var nextMode = "401";
        var handler = new CapturingHandler((_, _) => nextMode switch
        {
            "401" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("bad key") }),
            "404" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("no model") }),
            "503" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("down") }),
            "net" => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")),
            "badjson" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not-json", Encoding.UTF8, "application/json") }),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"恢复成功"}}]}""", Encoding.UTF8, "application/json") })
        });

        using var translator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "http://127.0.0.1:11434",
            Model = "hy-mt3:latest",
            StreamOutput = false,
            TimeoutSeconds = 5
        }, handler);
        translator.TranslationFailed += errors.Add;

        nextMode = "401";
        await translator.TranslateAsync("Hello", CancellationToken.None);
        Assert.Contains("鉴权失败", translator.LastErrorMessage);

        nextMode = "404";
        await translator.TranslateAsync("Hello", CancellationToken.None);
        Assert.Contains("不存在", translator.LastErrorMessage);
        Assert.Contains("hy-mt3:latest", translator.LastErrorMessage);

        nextMode = "503";
        await translator.TranslateAsync("Hello", CancellationToken.None);
        Assert.Contains("服务端异常", translator.LastErrorMessage);

        nextMode = "net";
        await translator.TranslateAsync("Hello", CancellationToken.None);
        Assert.Contains("无法连接翻译服务", translator.LastErrorMessage);

        nextMode = "badjson";
        await translator.TranslateAsync("Hello", CancellationToken.None);
        Assert.Contains("响应解析失败", translator.LastErrorMessage);

        nextMode = "ok";
        var ok = await translator.TranslateAsync("Hello", CancellationToken.None);
        Assert.Equal("恢复成功", ok);
        Assert.Null(translator.LastErrorMessage);
    }

    [Fact]
    public async Task TranslationWorker_ThrottlesSameError_AndResetsAfterSuccess()
    {
        var fake = new ErrorRaisingTranslator();
        using var worker = new TranslationWorker(fake, () => 1);
        var surfaced = new List<string>();
        worker.TranslationError += surfaced.Add;
        // 后订阅，确保工作线程已完成本次错误节流判断。成功则等到译文实际发布。
        using var processed = new SemaphoreSlim(0);
        fake.TranslationFailed += _ => processed.Release();
        worker.SubtitleTranslated += _ => processed.Release();
        worker.Start();

        async Task SendAsync(string input, string? error)
        {
            fake.ErrorToEmit = error;
            worker.Enqueue(input, 1);
            Assert.True(await processed.WaitAsync(TimeSpan.FromSeconds(5)), $"未处理 {input}");
        }

        await SendAsync("one", "无法连接翻译服务");
        await SendAsync("two", "无法连接翻译服务");
        Assert.Single(surfaced);

        await SendAsync("three", "翻译请求超时");
        Assert.Equal(2, surfaced.Count);
        await SendAsync("four", null);

        // After a successful translation, previous error can surface again immediately
        await SendAsync("five", "翻译请求超时");
        Assert.Equal(new[] { "无法连接翻译服务", "翻译请求超时", "翻译请求超时" }, surfaced);
    }

    private sealed class ErrorRaisingTranslator : ITranslator
    {
        public string? ErrorToEmit { get; set; }
        public event Action<string>? TranslationFailed;

        public Task<string> TranslateAsync(string englishText, CancellationToken cancellationToken)
        {
            if (ErrorToEmit is not null)
            {
                TranslationFailed?.Invoke(ErrorToEmit);
                return Task.FromResult(string.Empty);
            }
            return Task.FromResult($"zh:{englishText}");
        }
    }
}
