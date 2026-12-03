using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace IptvDesktop.LiveCaption.Translation;

/// <summary>Serial, bounded local translation queue with generation/expiry filtering.</summary>
public sealed class TranslationService : IDisposable
{
    private readonly TranslationOptions _options;
    private readonly LlamaServerManager _server;
    private readonly Channel<TranslationRequest> _queue;
    private readonly CancellationTokenSource _cts = new();
    private HttpClient? _http;
    private Task? _worker;
    private long _generation;
    private int _dropped;
    private bool _disposed;

    public TranslationService(TranslationOptions options)
    {
        _options = options;
        string cpuExe = string.IsNullOrWhiteSpace(options.CpuExecutable) ? options.ServerExecutable : options.CpuExecutable;
        _server = new LlamaServerManager(
            cpuExe,
            options.CudaExecutable,
            options.ModelPath,
            options.ContextSize,
            options.Threads,
            options.PreferGpu);
        _queue = Channel.CreateBounded<TranslationRequest>(new BoundedChannelOptions(options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public bool IsRunning => _server.IsRunning;
    public bool UsingGpu => _server.UsingGpu;
    public long Generation => Interlocked.Read(ref _generation);
    public int DroppedRequests => Interlocked.CompareExchange(ref _dropped, 0, 0);

    public void SetGeneration(long generation) => Interlocked.Exchange(ref _generation, generation);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _server.StartAsync(cancellationToken);
        _http = new HttpClient
        {
            BaseAddress = new Uri(_server.BaseUrl),
            Timeout = TimeSpan.FromSeconds(_options.RequestTimeoutSeconds),
        };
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
        var body = new
        {
            prompt,
            n_predict = _options.MaxTokens,
            temperature = _options.Temperature,
            top_p = _options.TopP,
            top_k = _options.TopK,
            repeat_penalty = _options.RepeatPenalty,
            stop = new[] { "</s>", "<|im_end|>", "<|end|>", "\n\n" },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "completion")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        using var resp = await _http!.SendAsync(req, token);
        string raw = await resp.Content.ReadAsStringAsync(token);
        sw.Stop();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"llama-server {(int)resp.StatusCode}: {raw}");
        using var doc = JsonDocument.Parse(raw);
        string text = doc.RootElement.TryGetProperty("content", out var content) ? content.GetString() ?? "" : "";
        return new TranslationResult { Text = text.Trim(), ElapsedMilliseconds = sw.ElapsedMilliseconds };
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        _cts.Cancel();
        _queue.Writer.TryComplete();
        if (_worker != null)
        {
            try { await _worker.WaitAsync(cancellationToken); } catch { }
        }
        _http?.Dispose();
        _http = null;
        await _server.StopAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _cts.Dispose();
        _server.Dispose();
    }
}
