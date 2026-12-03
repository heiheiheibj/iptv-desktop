using IptvDesktop.LiveCaption.Audio;
using IptvDesktop.LiveCaption.Caption;
using IptvDesktop.LiveCaption.Infrastructure;
using IptvDesktop.LiveCaption.Recognition;
using IptvDesktop.LiveCaption.Translation;

namespace IptvDesktop.LiveCaption;

/// <summary>Top-level coordinator: capture -> rolling ASR -> translation -> subtitles.</summary>
public sealed class LiveCaptionService : IDisposable
{
    private readonly CaptionConfiguration _config;
    private readonly AudioPipeline _audioPipeline = new();
    private readonly AudioSegmenter _segmenter;
    private readonly WhisperService _whisper;
    private readonly TranslationService _translation;
    private readonly SubtitleManager _subtitles;
    private readonly CaptionPipeline _pipeline;
    private readonly SemaphoreSlim _windowGate = new(1, 1);
    private readonly CaptionDiagnostics _diagnostics = new();
    private AudioCaptureService? _capture;
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private int _droppedWindows;

    public LiveCaptionService(CaptionConfiguration config)
    {
        _config = config;
        _segmenter = new AudioSegmenter(config.Recognition.WindowSeconds, config.Recognition.StepSeconds);
        _whisper = new WhisperService(config.Recognition);
        _translation = new TranslationService(config.Translation);
        _subtitles = new SubtitleManager(config.SubtitleDisplayMilliseconds, config.SubtitleDelayMilliseconds);
        _pipeline = new CaptionPipeline(_whisper, _translation, _subtitles);
        _subtitles.SubtitleReady += s => SubtitleReady?.Invoke(s);
        _audioPipeline.AudioReceived += OnAudioReceived;
    }

    public bool IsRunning => _capture?.IsCapturing ?? false;
    public long GenerationId => _pipeline.GenerationId;
    public int DroppedWindows => Interlocked.CompareExchange(ref _droppedWindows, 0, 0);
    public CaptionDiagnostics Diagnostics => _diagnostics;
    public event Action<CaptionSegment>? SubtitleReady;
    public event Action<string>? Error;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await _translation.StartAsync(_cts.Token);
        _whisper.LoadModel();
        _capture = AudioCaptureFactory.Create(_config.CaptureMode, _audioPipeline);
        _capture.Error += message => Error?.Invoke(message);
        await _capture.StartAsync(_cts.Token);
        CaptionLog.Info($"字幕服务启动，GenerationId={GenerationId}，设备={_capture.DeviceName}");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_capture != null)
        {
            _capture.Dispose();
            _capture = null;
        }
        _segmenter.Reset();
        await _translation.StopAsync(cancellationToken);
        _cts?.Cancel();
        CaptionLog.Info("字幕服务停止");
    }

    public void SwitchChannel()
    {
        long generation = _pipeline.NextGeneration();
        CaptionLog.Info($"频道切换，GenerationId={generation}");
    }

    public void SetPaused(bool paused) => _pipeline.SetPaused(paused);

    public void SetCaptionDelay(int milliseconds) => _subtitles.SetDelayMilliseconds(milliseconds);

    private async void OnAudioReceived(AudioChunk chunk)
    {
        _diagnostics.AudioBlock();
        if (!await _windowGate.WaitAsync(0))
        {
            Interlocked.Increment(ref _droppedWindows);
            _diagnostics.DroppedWindow();
            return;
        }
        try
        {
            if (!_segmenter.TryTakeWindow(chunk.Samples, chunk.Timestamp, out float[] window, out _)) return;
            _diagnostics.Window();
            await _pipeline.ProcessWindowAsync(window, _config.Recognition.Language, _cts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            CaptionLog.Error(ex.ToString());
            Error?.Invoke(ex.Message);
        }
        finally
        {
            _windowGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _audioPipeline.AudioReceived -= OnAudioReceived;
        _audioPipeline.Dispose();
        _whisper.Dispose();
        _translation.Dispose();
        _windowGate.Dispose();
        _cts?.Dispose();
    }
}
