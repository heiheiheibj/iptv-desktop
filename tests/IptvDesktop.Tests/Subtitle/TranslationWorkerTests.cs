using System.Net;
using System.Text;
using System.Text.Json;
using IptvDesktop.Config;
using IptvDesktop.Translation;

namespace IptvDesktop.Tests.Subtitle;

public class TranslationWorkerTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public List<string> RequestBodies { get; } = new();

        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            RequestBodies.Add(body);
            return await _handler(request, cancellationToken);
        }
    }

    [Fact]
    public async Task HttpTranslator_SendsSystemPromptAndSingleSentenceWeakContext_AndClearsOnSwitch()
    {
        var handler = new StubHttpHandler((_, _) =>
        {
            var json = """{"choices":[{"message":{"content":"你好，世界。"}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var translator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "https://api.example.com/v1",
            ApiKey = "sk-test",
            Model = "gpt-test",
            TimeoutSeconds = 5
        }, handler);

        var first = await translator.TranslateAsync("Hello world.", CancellationToken.None);
        Assert.Equal("你好，世界。", first);

        var second = await translator.TranslateAsync("He is here.", CancellationToken.None);
        Assert.Equal("你好，世界。", second);

        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("只输出简体中文译文", handler.RequestBodies[0]);
        Assert.DoesNotContain("前文参考", handler.RequestBodies[0]);
        Assert.Contains("前文参考", handler.RequestBodies[1]);
        Assert.Contains("Hello world.", handler.RequestBodies[1]);

        translator.ClearContext();
        await translator.TranslateAsync("Next channel.", CancellationToken.None);
        Assert.DoesNotContain("前文参考", handler.RequestBodies[2]);
    }

    [Fact]
    public async Task HttpTranslator_HandlesHttpErrorTimeoutAndMissingConfigGracefully()
    {
        using var unconfigured = new HttpTranslator(new SubtitleOptions.TranslationOptions());
        Assert.Equal(string.Empty, await unconfigured.TranslateAsync("Hello", CancellationToken.None));

        var errorHandler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("server error")
        }));
        using var errorTranslator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "https://api.example.com/v1/chat/completions",
            Model = "m"
        }, errorHandler);
        Assert.Equal(string.Empty, await errorTranslator.TranslateAsync("Hello", CancellationToken.None));

        var slowHandler = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(5000, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var timeoutTranslator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "https://api.example.com/v1/chat/completions",
            Model = "m",
            TimeoutSeconds = 2
        }, slowHandler);
        Assert.Equal(string.Empty, await timeoutTranslator.TranslateAsync("Hello", CancellationToken.None));
    }

    [Fact]
    public async Task TranslationWorker_OverwritesPendingSlot_AndDiscardsStaleGeneration()
    {
        long gen = 1;
        var startedFirst = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        var outputs = new List<TranslatedSubtitle>();

        var fake = new DelegateTranslator(async (text, ct) =>
        {
            if (text == "first")
            {
                startedFirst.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }
            return $"zh:{text}";
        });

        using var worker = new TranslationWorker(fake, () => Volatile.Read(ref gen));
        worker.SubtitleTranslated += s => outputs.Add(s);
        worker.Start();

        worker.Enqueue("first", 1);
        await startedFirst.Task;

        // While first is in-flight, second is queued and immediately overwritten by third
        worker.Enqueue("second", 1);
        worker.Enqueue("third", 1);
        Assert.Equal(1, worker.OverwrittenCount);

        releaseFirst.SetResult();
        await Task.Delay(150);

        Assert.Equal(new[] { "zh:first", "zh:third" }, outputs.Select(o => o.ChineseText).ToArray());

        // Stale generation discard test
        Volatile.Write(ref gen, 2);
        worker.Enqueue("stale", 1);
        await Task.Delay(50);
        Assert.Equal(2, outputs.Count);
    }

    private sealed class DelegateTranslator : ITranslator
    {
        private readonly Func<string, CancellationToken, Task<string>> _fn;
        public DelegateTranslator(Func<string, CancellationToken, Task<string>> fn) => _fn = fn;
        public Task<string> TranslateAsync(string englishText, CancellationToken cancellationToken) => _fn(englishText, cancellationToken);
    }
}
