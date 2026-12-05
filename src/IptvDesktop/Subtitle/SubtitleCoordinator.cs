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
            translationWorker.Enqueue(u.EnglishText, u.GenerationId);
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

        _subtitleForm.ShowSubtitle(item.ChineseText);
        AppLog.Info("[Subtitle] Displayed");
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
                if (_subtitleForm.InvokeRequired)
                    _subtitleForm.BeginInvoke(_subtitleForm.Dispose);
                else
                    _subtitleForm.Dispose();
            }
            catch { }
        }
    }
}
