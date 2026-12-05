using System.Diagnostics;
using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Services;
using NAudio.Wave;

namespace IptvDesktop.Speech;

public sealed record RecognizedUtterance(string EnglishText, long GenerationId, int ChunkMs, long RecognitionMs);

/// <summary>
/// Background recognition pipeline: pulls 48kHz stereo PCM from <see cref="AudioBuffer"/>,
/// resamples to 16kHz mono via <see cref="AudioResampler"/>, segments speech via <see cref="SpeechChunker"/>,
/// maintains a bounded queue (max 2 chunks, drop-oldest), and runs <see cref="WhisperService"/>.
/// </summary>
public sealed class SpeechRecognitionWorker : IDisposable
{
    private readonly SubtitleOptions _options;
    private readonly AudioBuffer _audioBuffer;
    private readonly WaitHandle _audioSignal;
    private readonly AudioResampler _resampler = new();
    private readonly SpeechChunker _chunker;
    private readonly WhisperService _whisper;
    private readonly Func<long> _getGenerationId;

    private readonly object _queueGate = new();
    private readonly Queue<SpeechChunk> _chunkQueue = new();
    private readonly SemaphoreSlim _chunkAvailable = new(0);

    private CancellationTokenSource? _cts;
    private Task? _chunkTask;
    private Task? _inferTask;
    private volatile bool _paused;
    private volatile bool _running;
    private volatile bool _disposed;

    public event Action<RecognizedUtterance>? UtteranceRecognized;
    public event Action<string>? WorkerError;

    public SpeechRecognitionWorker(
        SubtitleOptions options,
        AudioBuffer audioBuffer,
        WaitHandle audioSignal,
        WhisperService whisper,
        Func<long> getGenerationId)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _audioBuffer = audioBuffer ?? throw new ArgumentNullException(nameof(audioBuffer));
        _audioSignal = audioSignal ?? throw new ArgumentNullException(nameof(audioSignal));
        _whisper = whisper ?? throw new ArgumentNullException(nameof(whisper));
        _getGenerationId = getGenerationId ?? throw new ArgumentNullException(nameof(getGenerationId));
        _chunker = new SpeechChunker(_options.Speech);
    }

    public bool IsRunning => _running && !_disposed;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _running)
            return;

        await _whisper.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _running = true;
        var token = _cts.Token;
        _chunkTask = Task.Factory.StartNew(() => ChunkLoop(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _inferTask = Task.Run(() => InferenceLoopAsync(token), token);
    }

    public void SetPaused(bool paused) => _paused = paused;

    public void ResetForChannelSwitch()
    {
        _audioBuffer.Clear();
        _resampler.Reset();
        _chunker.Reset();
        _whisper.ResetHistory();

        lock (_queueGate)
        {
            _chunkQueue.Clear();
            while (_chunkAvailable.CurrentCount > 0)
                _chunkAvailable.Wait(0);
        }
    }

    private void ChunkLoop(CancellationToken token)
    {
        // 每次读取约 100ms 的 48kHz 双声道采样（9600 floats）
        var readBuffer = new float[AudioResampler.SourceSampleRate * AudioResampler.SourceChannels / 10];
        WaveFileWriter? debugWav = null;
        int debugSamplesWritten = 0;
        int debugTargetSamples = _options.Audio.DebugWavSeconds * AudioResampler.TargetSampleRate;

        try
        {
            if (_options.Audio.ExportDebugWav)
            {
                var dir = Path.Combine(CacheStore.CacheDirectory, "logs");
                Directory.CreateDirectory(dir);
                var wavPath = Path.Combine(dir, $"debug-16k-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
                debugWav = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
                AppLog.Info($"[Audio] 已开启阶段二调试 WAV 导出：{wavPath}");
            }

            while (!token.IsCancellationRequested && !_disposed)
            {
                if (_paused)
                {
                    _audioSignal.WaitOne(100);
                    continue;
                }

                int read = _audioBuffer.Read(readBuffer, 0, readBuffer.Length);
                if (read <= 0)
                {
                    _audioSignal.WaitOne(50);
                    continue;
                }

                long gen = _getGenerationId();
                float[] mono16k = _resampler.ProcessStereo48kToMono16k(readBuffer.AsSpan(0, read));
                if (mono16k.Length == 0)
                    continue;

                if (debugWav is not null && debugSamplesWritten < debugTargetSamples)
                {
                    int toWrite = Math.Min(mono16k.Length, debugTargetSamples - debugSamplesWritten);
                    debugWav.WriteSamples(mono16k, 0, toWrite);
                    debugSamplesWritten += toWrite;
                    if (debugSamplesWritten >= debugTargetSamples)
                    {
                        debugWav.Dispose();
                        debugWav = null;
                        AppLog.Info("[Audio] 调试 WAV 导出已完成");
                    }
                }

                var chunks = _chunker.PushSamples(mono16k, gen);
                foreach (var chunk in chunks)
                {
                    if (chunk.GenerationId != _getGenerationId())
                        continue;

                    EnqueueBounded(chunk);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("[Speech] ChunkLoop 异常", ex);
            WorkerError?.Invoke($"音频切分异常：{ex.Message}");
        }
        finally
        {
            debugWav?.Dispose();
        }
    }

    private void EnqueueBounded(SpeechChunk chunk)
    {
        int maxQueued = _options.Speech.MaxQueuedChunks;
        bool droppedOldest = false;
        lock (_queueGate)
        {
            while (_chunkQueue.Count >= maxQueued)
            {
                _chunkQueue.Dequeue();
                droppedOldest = true;
            }
            _chunkQueue.Enqueue(chunk);
            if (_chunkAvailable.CurrentCount < _chunkQueue.Count)
                _chunkAvailable.Release();
        }

        if (droppedOldest)
            AppLog.Warn("[Speech] 识别队列已满，已丢弃最旧音频块以控制延迟");
    }

    private async Task InferenceLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                await _chunkAvailable.WaitAsync(token).ConfigureAwait(false);

                SpeechChunk? chunk = null;
                lock (_queueGate)
                {
                    if (_chunkQueue.Count > 0)
                        chunk = _chunkQueue.Dequeue();
                }

                if (chunk is null || _paused)
                    continue;

                if (chunk.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (before Whisper)");
                    continue;
                }

                var sw = Stopwatch.StartNew();
                string english;
                try
                {
                    english = await _whisper.RecognizeAsync(chunk.Samples, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppLog.Error("[Speech] 单次识别异常（已跳过本段）", ex);
                    continue;
                }
                sw.Stop();

                if (chunk.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (after Whisper)");
                    continue;
                }

                if (string.IsNullOrEmpty(english))
                    continue;

                AppLog.Info($"[Speech] ChunkMs={chunk.DurationMs} RecognitionMs={sw.ElapsedMilliseconds} English={english}");
                UtteranceRecognized?.Invoke(new RecognizedUtterance(english, chunk.GenerationId, chunk.DurationMs, sw.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("[Speech] InferenceLoop 异常", ex);
            WorkerError?.Invoke($"语音识别异常：{ex.Message}");
        }
    }

    public void Stop()
    {
        _running = false;
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }

        try { Task.WaitAll(new[] { _chunkTask ?? Task.CompletedTask, _inferTask ?? Task.CompletedTask }, 1500); } catch { }
        _chunkTask = null;
        _inferTask = null;
        cts?.Dispose();
        ResetForChannelSwitch();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        _chunkAvailable.Dispose();
    }
}
