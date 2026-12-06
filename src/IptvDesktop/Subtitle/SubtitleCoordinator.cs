using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Services;
using IptvDesktop.Speech;
using IptvDesktop.Translation;

namespace IptvDesktop.Subtitle;

/// <summary>
/// Orchestrates the subtitle pipeline: VlcAudioOutput -> SpeechRecognitionWorker -> TranslationWorker -> SubtitleForm,
/// enforcing global atomic GenerationId isolation across channel switches, pause/resume, stop, and shutdown.
/// </summary>
public sealed class SubtitleCoordinator : IDisposable
{
    private readonly SubtitleOptions _options;
    private readonly VlcAudioOutput _audioOutput;
    private readonly WhisperService _whisper;
    private readonly HttpTranslator _translator;
    private readonly SubtitleForm _subtitleForm;

    private SpeechRecognitionWorker? _speechWorker;
    private TranslationWorker? _translationWorker;
    private long _generationId;
    private long _latestFinalizedSeq;
    private volatile bool _enabled;
    private volatile bool _paused;
    private volatile bool _disposed;

    public SubtitleCoordinator(
        SubtitleOptions options,
        VlcAudioOutput audioOutput,
        SubtitleForm? subtitleForm = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Normalize();
        _audioOutput = audioOutput ?? throw new ArgumentNullException(nameof(audioOutput));
        _whisper = new WhisperService(_options.Speech);
        _translator = new HttpTranslator(_options.Translation, handler: null, () => _options.Speech.Language);
        _subtitleForm = subtitleForm ?? new SubtitleForm(_options.Subtitle);
    }

    public bool IsEnabled => _enabled && !_disposed;
    public long CurrentGenerationId => Volatile.Read(ref _generationId);
    public SubtitleOptions Options => _options;
    public SubtitleForm SubtitleWindow => _subtitleForm;
    public event Action<string>? SubtitleCommitted;
    public event Action<string, string>? SubtitleFinalizedPair;

    public event Action<string>? StatusMessage;

    public async Task EnableAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _enabled)
            return;

        if (!_audioOutput.IsAttached)
            throw new InvalidOperationException("自定义音频输出未启用（已处于原生回退模式），无法采集音频流。");

        NextGeneration();

        var translationWorker = new TranslationWorker(_translator, () => CurrentGenerationId);
        translationWorker.SubtitleTranslated += OnSubtitleTranslated;
        translationWorker.TranslationError += OnTranslationError;
        translationWorker.Start();

        var speechWorker = new SpeechRecognitionWorker(
            _options,
            _audioOutput.RecognitionBuffer,
            _audioOutput.RecognitionSignal,
            _whisper,
            () => CurrentGenerationId);

        speechWorker.UtteranceRecognized += u =>
        {
            if (!_enabled || _paused || u.GenerationId != CurrentGenerationId)
            {
                if (u.GenerationId != CurrentGenerationId)
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (before EnqueueTranslate)");
                return;
            }
            if (u.IsPartial)
            {
                if (u.UtteranceSeq > 0 && u.UtteranceSeq < Volatile.Read(ref _latestFinalizedSeq))
                    return;
            }
            else if (u.UtteranceSeq > 0)
            {
                Volatile.Write(ref _latestFinalizedSeq, u.UtteranceSeq);
            }
            translationWorker.Enqueue(u.EnglishText, u.GenerationId, u.IsPartial, u.UtteranceSeq);
        };
        speechWorker.WorkerError += msg => StatusMessage?.Invoke(msg);

        try
        {
            var warmupTask = _translator.WarmUpAsync(cancellationToken);
            await speechWorker.StartAsync(cancellationToken).ConfigureAwait(false);
            _ = warmupTask;
        }
        catch
        {
            speechWorker.Dispose();
            translationWorker.Dispose();
            throw;
        }

        _translationWorker = translationWorker;
        _speechWorker = speechWorker;
        _enabled = true;
        _audioOutput.CaptureEnabled = true;

        if (string.IsNullOrWhiteSpace(_options.Translation.Endpoint) ||
            string.IsNullOrWhiteSpace(_options.Translation.Model))
        {
            StatusMessage?.Invoke("实时字幕已启动（提示：尚未配置 HTTP 翻译 Endpoint/Model，请右键「字幕」按钮填写）");
        }
    }

    public void Disable()
    {
        if (!_enabled)
            return;

        _enabled = false;
        _audioOutput.CaptureEnabled = false;
        NextGeneration();

        var speech = _speechWorker;
        _speechWorker = null;
        var translation = _translationWorker;
        _translationWorker = null;

        speech?.Dispose();
        translation?.Dispose();
        _subtitleForm.ClearSubtitle();
    }

    public long NextGeneration()
    {
        long gen = Interlocked.Increment(ref _generationId);
        Volatile.Write(ref _latestFinalizedSeq, 0);
        AppLog.Info($"[Subtitle] GenerationId -> {gen}");
        return gen;
    }

    public void OnChannelSwitching()
    {
        NextGeneration();
        _audioOutput.ClearBuffers();
        _speechWorker?.ResetForChannelSwitch();
        _translationWorker?.CancelAndReset();
        _subtitleForm.ClearSubtitle();
    }

    public void OnStopped()
    {
        NextGeneration();
        _paused = false;
        _audioOutput.ClearBuffers();
        _speechWorker?.SetPaused(false);
        _speechWorker?.ResetForChannelSwitch();
        _translationWorker?.SetPaused(false);
        _translationWorker?.CancelAndReset();
        _subtitleForm.SetPaused(false);
        _subtitleForm.ClearSubtitle();
    }

    public void OnPaused(bool paused)
    {
        _paused = paused;
        _speechWorker?.SetPaused(paused);
        _translationWorker?.SetPaused(paused);
        _subtitleForm.SetPaused(paused);
    }

    public async Task SwitchLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        var normalized = SubtitleOptions.NormalizeLanguage(language);
        _options.Speech.Language = normalized;
        SubtitleOptionsStore.Save(_options);

        OnChannelSwitching();
        if (_enabled)
            await _whisper.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
    }

    public void ApplyDisplayOptions()
    {
        _options.Normalize();
        _subtitleForm.ApplyOptions(_options.Subtitle);
    }

    public void UpdateVideoBounds(Rectangle videoScreenBounds)
    {
        if (!_disposed && _enabled)
            _subtitleForm.UpdateAnchorBounds(videoScreenBounds);
    }

    private void OnSubtitleTranslated(TranslatedSubtitle item)
    {
        if (_disposed || !_enabled || _paused)
            return;

        if (item.GenerationId != CurrentGenerationId)
        {
            AppLog.Info("[Subtitle] OldGenerationDiscarded (before Display)");
            return;
        }

        if (item.IsPartial && item.UtteranceSeq > 0 && item.UtteranceSeq < Volatile.Read(ref _latestFinalizedSeq))
            return;

        bool immediate = item.IsPartial || item.IsStreamingChunk || _options.Speech.StreamingPreview;
        var displayText = _options.Subtitle.ShowBilingual && !string.IsNullOrWhiteSpace(item.SourceText)
            ? $"{item.SourceText.Trim()}\n{item.ChineseText}"
            : item.ChineseText;
        _subtitleForm.ShowSubtitle(displayText, immediate);
        if (!item.IsPartial && !item.IsStreamingChunk && !string.IsNullOrWhiteSpace(item.ChineseText))
        {
            SubtitleCommitted?.Invoke(item.ChineseText);
            SubtitleFinalizedPair?.Invoke(item.SourceText ?? string.Empty, item.ChineseText);
        }
        AppLog.Info($"[Subtitle] Displayed{(immediate ? " (Immediate)" : string.Empty)}");
    }

    private void OnTranslationError(string message)
    {
        if (_disposed || !_enabled || _paused || string.IsNullOrWhiteSpace(message))
            return;

        _subtitleForm.ShowSubtitle($"[翻译提示] {message}", immediate: true);
        StatusMessage?.Invoke(message);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Disable();
        _translator.Dispose();
        _whisper.Dispose();
        if (!_subtitleForm.IsDisposed)
        {
            try
            {
                if (_subtitleForm.InvokeRequired && _subtitleForm.IsHandleCreated)
                {
                    _subtitleForm.BeginInvoke(new Action(() =>
                    {
                        if (!_subtitleForm.IsDisposed)
                            _subtitleForm.Dispose();
                    }));
                }
                else if (!_subtitleForm.InvokeRequired)
                {
                    _subtitleForm.Dispose();
                }
            }
            catch { }
        }
    }
}
