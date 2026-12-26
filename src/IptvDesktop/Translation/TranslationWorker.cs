using System.Diagnostics;
using IptvDesktop.Services;

namespace IptvDesktop.Translation;

public sealed record TranslatedSubtitle(
    string ChineseText,
    long GenerationId,
    long RequestMs,
    bool IsPartial = false,
    bool IsStreamingChunk = false,
    long UtteranceSeq = 0,
    string SourceText = "");

/// <summary>
/// Single-worker translation scheduler with a capacity-1 overwrite pending slot.
/// Supports incremental SSE streaming updates and shields finalized utterances from partial overwrites.
/// </summary>
public sealed class TranslationWorker : IDisposable
{
    private sealed record PendingRequest(string EnglishText, long GenerationId, bool IsPartial, long UtteranceSeq);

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
    /// <summary>已入队的最新句序号：在途请求若已落后于它，其草稿/定稿不得覆盖新句。</summary>
    private long _latestEnqueuedSeq;
    private string? _lastErrorText;
    private long _lastErrorTick;
    private const long ErrorNotifyCooldownMs = 12_000;

    public event Action<TranslatedSubtitle>? SubtitleTranslated;
    public event Action<string>? TranslationError;

    public TranslationWorker(ITranslator translator, Func<long> getGenerationId)
    {
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
        _getGenerationId = getGenerationId ?? throw new ArgumentNullException(nameof(getGenerationId));
        _translator.TranslationFailed += OnTranslatorFailed;
    }

    public long OverwrittenCount => Interlocked.Read(ref _overwrittenCount);

    public void Start()
    {
        if (_disposed || _workerTask is not null)
            return;

        _workerCts = new CancellationTokenSource();
        var token = _workerCts.Token;
        _workerTask = Task.Run(() => RunLoopAsync(token));
    }

    public void SetPaused(bool paused) => _paused = paused;

    public void Enqueue(string englishText, long generationId, bool isPartial = false, long utteranceSeq = 0)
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
            // 槽位里只要排着完整定稿，任何草稿都必须让位：下一句草稿不得挤掉上一句已说完的整句。
            // 否则该定稿既不显示，也不进字幕历史与录像 SRT。新一句定稿才允许替换旧定稿。
            if (_pendingSlot is { IsPartial: false } && isPartial)
                return;

            // 仅真正入队的句子推进序号，避免被丢弃的草稿压掉在途草稿的流式刷新。
            if (utteranceSeq > 0 && utteranceSeq > _latestEnqueuedSeq)
                _latestEnqueuedSeq = utteranceSeq;

            if (_pendingSlot is not null)
                overwritten = true;
            _pendingSlot = new PendingRequest(englishText, generationId, isPartial, utteranceSeq);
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
            _latestEnqueuedSeq = 0;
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
                    string chinese = await _translator.TranslateAsync(
                        item.EnglishText,
                        item.IsPartial,
                        streamedText =>
                        {
                            if (_paused || item.GenerationId != _getGenerationId())
                                return;
                            if (item.UtteranceSeq > 0 && item.UtteranceSeq < Interlocked.Read(ref _latestEnqueuedSeq))
                                return;
                            SubtitleTranslated?.Invoke(new TranslatedSubtitle(
                                streamedText, item.GenerationId, sw.ElapsedMilliseconds,
                                item.IsPartial, IsStreamingChunk: true, item.UtteranceSeq, item.EnglishText));
                        },
                        requestCts!.Token).ConfigureAwait(false);
                    sw.Stop();

                    if (item.GenerationId != _getGenerationId())
                    {
                        AppLog.Info("[Subtitle] OldGenerationDiscarded (after Translate)");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(chinese) || _paused)
                        continue;

                    lock (_slotGate)
                    {
                        _lastErrorText = null;
                        _lastErrorTick = 0;
                    }

                    if (AppLog.VerboseTranscriptLogging)
                        AppLog.Info($"[Translate] {(item.IsPartial ? "Partial" : "Final")} Seq={item.UtteranceSeq} RequestMs={sw.ElapsedMilliseconds} Chinese={chinese}");
                    else
                        AppLog.Info($"[Translate] {(item.IsPartial ? "Partial" : "Final")} Seq={item.UtteranceSeq} RequestMs={sw.ElapsedMilliseconds} Len={chinese.Length}");

                    SubtitleTranslated?.Invoke(new TranslatedSubtitle(
                        chinese.Trim(), item.GenerationId, sw.ElapsedMilliseconds,
                        item.IsPartial, IsStreamingChunk: false, item.UtteranceSeq, item.EnglishText));
                }
                catch (OperationCanceledException)
                {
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

    private void OnTranslatorFailed(string message)
    {
        if (_disposed || _paused || string.IsNullOrWhiteSpace(message))
            return;

        long now = Environment.TickCount64;
        lock (_slotGate)
        {
            if (string.Equals(_lastErrorText, message, StringComparison.Ordinal) &&
                _lastErrorTick != 0 &&
                now - _lastErrorTick < ErrorNotifyCooldownMs)
            {
                return;
            }
            _lastErrorText = message;
            _lastErrorTick = now;
        }

        TranslationError?.Invoke(message);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _translator.TranslationFailed -= OnTranslatorFailed;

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
