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
    private readonly IWhisperService _whisper;
    private readonly TranslationService _translation;
    private readonly SubtitleManager _subtitles;
    private readonly CaptionPipeline _pipeline;
    private readonly SemaphoreSlim _windowGate = new(1, 1);
    private readonly CaptionDiagnostics _diagnostics = new();
    private AudioCaptureService? _capture;
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private int _droppedWindows;
    private int _noWindowCount;

    public LiveCaptionService(CaptionConfiguration config)
    {
        _config = config;
        _segmenter = new AudioSegmenter(config.Recognition.WindowSeconds, config.Recognition.StepSeconds);
        _whisper = new WhisperProcessService(config.Recognition);
        _translation = new TranslationService(config.Translation);
        _subtitles = new SubtitleManager(config.SubtitleDisplayMilliseconds, config.SubtitleDelayMilliseconds);
        _pipeline = new CaptionPipeline(_whisper, _translation, _subtitles);
        _subtitles.SubtitleReady += s => SubtitleReady?.Invoke(s);
        _subtitles.SubtitleExpired += s => SubtitleExpired?.Invoke(s);
        _audioPipeline.AudioReceived += OnAudioReceived;
    }

    public bool IsRunning => _capture?.IsCapturing ?? false;
    public long GenerationId => _pipeline.GenerationId;
    public int DroppedWindows => Interlocked.CompareExchange(ref _droppedWindows, 0, 0);
    public CaptionDiagnostics Diagnostics => _diagnostics;
    public event Action<CaptionSegment>? SubtitleReady;
    public event Action<CaptionSegment>? SubtitleExpired;
    public event Action<string>? Error;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await _translation.StartAsync(_cts.Token).ConfigureAwait(false);
        // LoadModel is a heavy native call (tens of seconds for large models);
        // keep it off the UI thread so the window stays responsive.
        await Task.Run(() => _whisper.LoadModel(), _cts.Token).ConfigureAwait(false);
        _capture = AudioCaptureFactory.Create(_config.CaptureMode, _audioPipeline);
        _capture.Error += message => Error?.Invoke(message);
        await _capture.StartAsync(_cts.Token).ConfigureAwait(false);
        CaptionLog.Info($"字幕服务启动，GenerationId={GenerationId}，设备={_capture.DeviceName}");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // 第一步就取消：让在飞的识别/翻译窗口尽快退出（whisper_full 原生调用无法中断，
        // 但至少不再往队列和新窗口里送活），避免关闭时堆积更多在飞任务。
        _cts?.Cancel();
        if (_capture != null)
        {
            _capture.Dispose();
            _capture = null;
        }
        _segmenter.Reset();
        await _translation.StopAsync(cancellationToken).ConfigureAwait(false);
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
            if (!_segmenter.TryTakeWindow(chunk.Samples, chunk.Timestamp, out float[] window, out _))
            {
                // 缓冲未满 4 秒属正常；每 10 个块记一次，便于确认音频是否真的在进来。
                if (Interlocked.Increment(ref _noWindowCount) % 10 == 0)
                    CaptionLog.Debug($"音频在采集但窗口未满（块 {_noWindowCount}，本块 {chunk.Samples.Length} 采样）");
                return;
            }
            _diagnostics.Window();
            await _pipeline.ProcessWindowAsync(window, _config.Recognition.Language, _cts?.Token ?? CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // 关闭字幕/换台取消在飞识别属正常流程，不记错误也不弹提示。
        }
        catch (Exception ex)
        {
            CaptionLog.Error(ex.ToString());
            Error?.Invoke(ex.Message);
        }
        finally
        {
            // 释放期间迟到的回调可能遇到已 Dispose 的 gate；async void 里抛出未处理异常
            // 会直接杀进程，必须吞掉。
            try { _windowGate.Release(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 带超时：StopAsync 里等待采集/翻译 worker 退出，worker 卡死时不能无限拖住调用方。
        try { StopAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
        _audioPipeline.AudioReceived -= OnAudioReceived;
        _audioPipeline.Dispose();
        _whisper.Dispose();
        _translation.Dispose();
        _windowGate.Dispose();
        _cts?.Dispose();
    }
}
