using System.Diagnostics;
using IptvDesktop.Services;

namespace IptvDesktop.Translation;

public sealed record TranslatedSubtitle(string ChineseText, long GenerationId, long RequestMs);

/// <summary>
/// Single-worker translation scheduler with a capacity-1 overwrite pending slot.
/// Never dispatches concurrent HTTP requests; newer English utterances overwrite unstarted stale ones
/// to prevent subtitle delay avalanche. Cancels in-flight request immediately on channel switch/stop.
/// </summary>
public sealed class TranslationWorker : IDisposable
{
    private sealed record PendingRequest(string EnglishText, long GenerationId);

    private readonly ITranslator _translator;
    private readonly Func<long> _getGenerationId;
    private readonly object _slotGate = new();
    private readonly SemaphoreSlim _signal = new(0, 1);

    private PendingRequest? _pendingSlot;
    private CancellationTokenSource? _workerCts;
    private CancellationTokenSource? _inFlightCts;
    private Task? _workerTask;
    private volatile bool _paused;
    private volatile bool _disposed;
    private long _overwrittenCount;

    public event Action<TranslatedSubtitle>? SubtitleTranslated;

    public TranslationWorker(ITranslator translator, Func<long> getGenerationId)
    {
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
        _getGenerationId = getGenerationId ?? throw new ArgumentNullException(nameof(getGenerationId));
    }

    public long OverwrittenCount => Interlocked.Read(ref _overwrittenCount);

    public void Start()
    {
        if (_disposed || _workerTask is not null)
            return;

        _workerCts = new CancellationTokenSource();
        _workerTask = Task.Run(() => RunLoopAsync(_workerCts.Token));
    }

    public void SetPaused(bool paused) => _paused = paused;

    public void Enqueue(string englishText, long generationId)
    {
        if (_disposed || _paused || string.IsNullOrWhiteSpace(englishText))
            return;
        if (generationId != _getGenerationId())
        {
            AppLog.Info("[Subtitle] OldGenerationDiscarded (before Translate)");
            return;
        }

        bool overwritten = false;
        lock (_slotGate)
        {
            if (_pendingSlot is not null)
                overwritten = true;
            _pendingSlot = new PendingRequest(englishText, generationId);
        }

        if (overwritten)
        {
            var total = Interlocked.Increment(ref _overwrittenCount);
            AppLog.Info($"[Translate] 待翻译槽位被新句覆盖（累计覆盖 {total} 次）");
        }

        try { _signal.Release(); } catch (SemaphoreFullException) { }
    }

    public void CancelAndReset()
    {
        CancellationTokenSource? inFlight;
        lock (_slotGate)
        {
            _pendingSlot = null;
            inFlight = _inFlightCts;
        }

        try { inFlight?.Cancel(); } catch { }

        if (_translator is HttpTranslator http)
            http.ClearContext();
    }

    private async Task RunLoopAsync(CancellationToken workerToken)
    {
        try
        {
            while (!workerToken.IsCancellationRequested && !_disposed)
            {
                await _signal.WaitAsync(workerToken).ConfigureAwait(false);

                PendingRequest? item;
                CancellationTokenSource? requestCts = null;
                lock (_slotGate)
                {
                    item = _pendingSlot;
                    _pendingSlot = null;
                    if (item is not null)
                    {
                        requestCts = CancellationTokenSource.CreateLinkedTokenSource(workerToken);
                        _inFlightCts = requestCts;
                    }
                }

                if (item is null)
                    continue;

                try
                {
                    if (_paused || item.GenerationId != _getGenerationId())
                    {
                        if (item.GenerationId != _getGenerationId())
                            AppLog.Info("[Subtitle] OldGenerationDiscarded (before HTTP)");
                        continue;
                    }

                    var sw = Stopwatch.StartNew();
                    string chinese = await _translator.TranslateAsync(item.EnglishText, requestCts!.Token).ConfigureAwait(false);
                    sw.Stop();

                    if (item.GenerationId != _getGenerationId())
                    {
                        AppLog.Info("[Subtitle] OldGenerationDiscarded (after Translate)");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(chinese) || _paused)
                        continue;

                    AppLog.Info($"[Translate] RequestMs={sw.ElapsedMilliseconds} Chinese={chinese}");
                    SubtitleTranslated?.Invoke(new TranslatedSubtitle(chinese.Trim(), item.GenerationId, sw.ElapsedMilliseconds));
                }
                catch (OperationCanceledException)
                {
                    // Cancelled by channel switch, stop, or shutdown.
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[Translate] 调度异常（已忽略）：{ex.Message}");
                }
                finally
                {
                    lock (_slotGate)
                    {
                        if (ReferenceEquals(_inFlightCts, requestCts))
                            _inFlightCts = null;
                    }
                    requestCts?.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        CancelAndReset();
        var cts = _workerCts;
        _workerCts = null;
        try { cts?.Cancel(); } catch { }
        try { _workerTask?.Wait(1000); } catch { }
        _workerTask = null;
        cts?.Dispose();
        _signal.Dispose();
    }
}
