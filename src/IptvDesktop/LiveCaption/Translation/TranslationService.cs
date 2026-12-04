using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace IptvDesktop.LiveCaption.Translation;

/// <summary>
/// Serial, bounded local translation queue backed by a local Ollama server.
/// Queue semantics (generation/expiry filtering) are unchanged; the transport is
/// POST /api/generate with stream=false, letting Ollama apply the model's chat template.
/// </summary>
public sealed class TranslationService : IDisposable
{
    private readonly TranslationOptions _options;
    private readonly OllamaClient _client;
    private readonly Channel<TranslationRequest> _queue;
    private readonly CancellationTokenSource _cts = new();
    private Task? _worker;
    private long _generation;
    private int _dropped;
    private bool _disposed;

    public TranslationService(TranslationOptions options)
    {
        _options = options;
        _client = new OllamaClient(options.OllamaUrl, options.OllamaModel, options);
        _queue = Channel.CreateBounded<TranslationRequest>(new BoundedChannelOptions(options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public bool IsRunning => _client.IsHealthy;
    public long Generation => Interlocked.Read(ref _generation);
    public int DroppedRequests => Interlocked.CompareExchange(ref _dropped, 0, 0);

    public void SetGeneration(long generation) => Interlocked.Exchange(ref _generation, generation);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _client.EnsureHealthyAsync(cancellationToken);
        _worker = Task.Run(() => PumpAsync(_cts.Token), _cts.Token);
    }

    public Task<TranslationResult> EnqueueAsync(string text, string sourceLanguage, long? generation = null)
    {
        long gen = generation ?? Generation;
        var request = new TranslationRequest(
            text,
            sourceLanguage,
            gen,
            DateTimeOffset.UtcNow.AddMilliseconds(_options.MaxAgeMilliseconds));
        if (_queue.Reader.Count >= _options.QueueCapacity)
        {
            Interlocked.Increment(ref _dropped);
            request.Completion.TrySetResult(TranslationResult.Fail("翻译队列已满，已丢弃过期片段", expired: true));
            return request.Completion.Task;
        }
        if (!_queue.Writer.TryWrite(request))
        {
            request.Completion.TrySetResult(TranslationResult.Fail("翻译服务已停止", expired: true));
        }
        return request.Completion.Task;
    }

    private async Task PumpAsync(CancellationToken token)
    {
        await foreach (var request in _queue.Reader.ReadAllAsync(token))
        {
            if (request.GenerationId != Generation || DateTimeOffset.UtcNow > request.ExpiresAt)
            {
                Interlocked.Increment(ref _dropped);
                request.Completion.TrySetResult(TranslationResult.Fail("片段已过期或频道已切换", expired: true));
                continue;
            }
            try
            {
                request.Completion.TrySetResult(await TranslateAsync(request, token));
            }
            catch (Exception ex)
            {
                request.Completion.TrySetResult(TranslationResult.Fail(ex.Message));
            }
        }
    }

    private async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        string prompt = PromptBuilder.Build(request.Text, _options.TargetLanguage);
        string text = await _client.GenerateAsync(prompt, token);
        sw.Stop();
        return new TranslationResult { Text = text.Trim(), ElapsedMilliseconds = sw.ElapsedMilliseconds };
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        _cts.Cancel();
        _queue.Writer.TryComplete();
        if (_worker != null)
        {
            // ConfigureAwait(false) + 超时：本方法可能被同步等待（Dispose），worker 卡在
            // Ollama 请求上时不能让等待方（尤其 UI 线程）永久阻塞。
            try { await _worker.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); } catch { }
        }
        _client.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().Wait(TimeSpan.FromSeconds(8)); } catch { }
        _cts.Dispose();
    }
}

/// <summary>Thin HTTP client for a local Ollama server (health check + non-streaming generate).</summary>
public sealed class OllamaClient : IDisposable
{
    private readonly TranslationOptions _options;
    private readonly HttpClient _http;
    private bool _healthy;

    public OllamaClient(string baseUrl, string model, TranslationOptions options)
    {
        _options = options;
        Model = model;
        _http = new HttpClient
        {
            BaseAddress = new Uri(EnsureTrailingSlash(baseUrl)),
            Timeout = TimeSpan.FromSeconds(Math.Max(10, options.RequestTimeoutSeconds)),
        };
    }

    public string Model { get; }
    public bool IsHealthy => _healthy;

    public async Task EnsureHealthyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await _http.GetAsync("api/tags", cancellationToken);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var models) || models.GetArrayLength() == 0)
                throw new InvalidOperationException(
                    $"Ollama 已连接但没有任何模型。请先导入翻译模型：ollama create {_options.OllamaModel} -f Config/Modelfile.hy-mt3");
            bool found = false;
            foreach (var m in models.EnumerateArray())
            {
                if ((m.TryGetProperty("name", out var n) ? n.GetString() : null)
                    ?.StartsWith(Model, StringComparison.OrdinalIgnoreCase) == true)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                throw new InvalidOperationException(
                    $"Ollama 中缺少模型 {Model}。请执行：ollama create {Model} -f Config/Modelfile.hy-mt3");
            _healthy = true;
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException(
                "无法连接本地 Ollama 服务（127.0.0.1:11434）。请确认 Ollama 正在运行（托盘图标或执行 ollama serve）。");
        }
    }

    public async Task<string> GenerateAsync(string prompt, CancellationToken token)
    {
        var body = new
        {
            model = Model,
            prompt,
            stream = false,
            options = new
            {
                num_predict = _options.MaxTokens,
                temperature = _options.Temperature,
                top_p = _options.TopP,
                top_k = _options.TopK,
                repeat_penalty = _options.RepeatPenalty,
                stop = new[] { "</s>", "<|im_end|>", "<|end|>" },
            },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/generate")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        using var resp = await _http.SendAsync(req, token);
        string raw = await resp.Content.ReadAsStringAsync(token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama {(int)resp.StatusCode}: {raw}");
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("response", out var response) ? response.GetString() ?? "" : "";
    }

    private static string EnsureTrailingSlash(string url) =>
        url.EndsWith('/') ? url : url + "/";

    public void Dispose() => _http.Dispose();
}
