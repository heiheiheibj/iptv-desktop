using System.Buffers;
using System.Runtime.InteropServices;
using IptvDesktop.Config;
using IptvDesktop.Services;
using LibVLCSharp.Shared;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace IptvDesktop.Audio;

/// <summary>
/// Takes over LibVLC 3.x audio output (fixed FL32/48000Hz/2ch), plays through NAudio WASAPI
/// with bounded buffer watermark protection, and duplicates unscaled PCM to an isolated recognition buffer.
/// </summary>
public sealed class VlcAudioOutput : IDisposable
{
    public const int FixedSampleRate = 48000;
    public const int FixedChannels = 2;
    private const int BytesPerSample = sizeof(float);
    private const int FrameAlignBytes = FixedChannels * BytesPerSample; // 8 bytes per stereo float32 frame
    private const double BytesPerMillisecond = FixedSampleRate * FrameAlignBytes / 1000.0;

    private readonly SubtitleOptions.AudioOptions _options;
    private readonly AudioBuffer _recognitionBuffer;
    private readonly AutoResetEvent _recognitionSignal = new(false);

    // Keep managed delegates referenced as fields so GC never collects them while LibVLC holds native pointers.
    private readonly MediaPlayer.LibVLCAudioPlayCb _playCb;
    private readonly MediaPlayer.LibVLCAudioPauseCb _pauseCb;
    private readonly MediaPlayer.LibVLCAudioResumeCb _resumeCb;
    private readonly MediaPlayer.LibVLCAudioFlushCb _flushCb;
    private readonly MediaPlayer.LibVLCAudioDrainCb _drainCb;
    private readonly MediaPlayer.LibVLCVolumeCb _volumeCb;

    private BufferedWaveProvider? _waveProvider;
    private WasapiOut? _wasapiOut;
    private volatile bool _isAttached;
    private volatile bool _isPaused;
    private volatile bool _captureEnabled;
    private volatile bool _playbackMuted;
    private float _playbackGain = 1.0f;
    private long _callbackCount;
    private long _overflowCount;
    private volatile bool _disposed;

    public event EventHandler<string>? AudioOutputFailed;

    public VlcAudioOutput(SubtitleOptions.AudioOptions options, int recognitionCapacitySeconds = 16)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _recognitionBuffer = new AudioBuffer(FixedSampleRate * FixedChannels * Math.Max(4, recognitionCapacitySeconds));

        _playCb = OnAudioPlay;
        _pauseCb = OnAudioPause;
        _resumeCb = OnAudioResume;
        _flushCb = OnAudioFlush;
        _drainCb = OnAudioDrain;
        _volumeCb = OnVolumeChanged;
    }

    public bool IsAttached => _isAttached && !_disposed;
    public AudioBuffer RecognitionBuffer => _recognitionBuffer;
    public WaitHandle RecognitionSignal => _recognitionSignal;
    public long CallbackCount => Interlocked.Read(ref _callbackCount);
    public long OverflowCount => Interlocked.Read(ref _overflowCount);
    public double BufferedMilliseconds => _waveProvider?.BufferedDuration.TotalMilliseconds ?? 0;

    public bool CaptureEnabled
    {
        get => _captureEnabled;
        set
        {
            _captureEnabled = value;
            if (!value)
                _recognitionBuffer.Clear();
        }
    }

    public void SetVolumeState(int volumePercent, bool muted)
    {
        Volatile.Write(ref _playbackGain, Math.Clamp(volumePercent / 100f, 0f, 1.25f));
        _playbackMuted = muted;
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        try
        {
            if (paused)
                _wasapiOut?.Pause();
            else
                _wasapiOut?.Play();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Audio] 切换暂停状态失败 paused={paused}: {ex.Message}");
        }
    }

    public void ClearBuffers()
    {
        _waveProvider?.ClearBuffer();
        _recognitionBuffer.Clear();
    }

    /// <summary>
    /// Initializes NAudio WASAPI first; only if initialization succeeds does it bind LibVLC callbacks.
    /// Returns false on failure so caller can keep native LibVLC audio output without muting audio.
    /// </summary>
    public bool TryAttach(MediaPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (_disposed)
            return false;

        try
        {
            var waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(FixedSampleRate, FixedChannels);
            var provider = new BufferedWaveProvider(waveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(Math.Max(1200, _options.MaxBufferMs * 2)),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            var wasapi = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 80);
            try
            {
                InitWasapiWithFallbackResampler(wasapi, provider);
            }
            catch
            {
                wasapi.Dispose();
                throw;
            }

            wasapi.PlaybackStopped += OnWasapiPlaybackStopped;
            wasapi.Play();

            _waveProvider = provider;
            _wasapiOut = wasapi;

            // LibVLC 3.0.x 的 libamem_plugin 仅支持 S16N（16 位有符号整数 PCM）；若传 FL32 会静默回退为 S16N
            // 导致样本缓冲区只有一半大小而越界崩溃。因此在回调边界固定 S16N/48000/2，再在托管侧无损转成 Float32。
            player.SetAudioFormat("S16N", FixedSampleRate, FixedChannels);
            player.SetAudioCallbacks(_playCb, _pauseCb, _resumeCb, _flushCb, _drainCb);
            player.SetVolumeCallback(_volumeCb);
            if (_options.AudioSyncOffsetMs != 0)
                player.SetAudioDelay(_options.AudioSyncOffsetMs * 1000L);

            _isAttached = true;
            AppLog.Info($"[Audio] Attached Input=S16N/{FixedSampleRate}/{FixedChannels} Output=FL32/{FixedSampleRate}/{FixedChannels} TargetMs={_options.TargetBufferMs} MaxMs={_options.MaxBufferMs} DeviceOut={wasapi.OutputWaveFormat.SampleRate}Hz/{wasapi.OutputWaveFormat.Channels}ch");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] NAudio WASAPI 初始化失败，保留 LibVLC 原生音频输出", ex);
            CleanupAudioDevice();
            return false;
        }
    }

    private static void InitWasapiWithFallbackResampler(WasapiOut wasapi, BufferedWaveProvider provider)
    {
        try
        {
            wasapi.Init(provider);
        }
        catch (Exception directEx)
        {
            // 若个别声卡不支持 48000Hz，在 NAudio 播放侧内部做格式适配，不改变 LibVLC 回调契约。
            var targetFormat = wasapi.OutputWaveFormat;
            AppLog.Warn($"[Audio] 声卡不直接接受 FL32/48000/2 ({directEx.Message})，启用播放侧内部适配 -> {targetFormat.SampleRate}Hz/{targetFormat.Channels}ch");

            ISampleProvider sampleProvider = provider.ToSampleProvider();
            if (targetFormat.Channels == 1 && sampleProvider.WaveFormat.Channels == 2)
                sampleProvider = new StereoToMonoSampleProvider(sampleProvider);
            else if (targetFormat.Channels == 2 && sampleProvider.WaveFormat.Channels == 1)
                sampleProvider = new MonoToStereoSampleProvider(sampleProvider);

            if (sampleProvider.WaveFormat.SampleRate != targetFormat.SampleRate)
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, targetFormat.SampleRate);

            wasapi.Init(sampleProvider);
        }
    }

    private void OnWasapiPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || !_isAttached || e.Exception is null)
            return;

        AppLog.Error("[Audio] WASAPI 播放异常中断", e.Exception);
        _isAttached = false;
        AudioOutputFailed?.Invoke(this, $"音频设备输出中断：{e.Exception.Message}");
    }

    private void OnAudioPlay(IntPtr data, IntPtr samples, uint count, long pts)
    {
        if (_disposed || !_isAttached || samples == IntPtr.Zero || count == 0)
            return;

        var provider = _waveProvider;
        if (provider is null)
            return;

        short[]? s16 = null;
        float[]? pcm = null;
        byte[]? playBytes = null;
        try
        {
            int sampleCount = checked((int)count * FixedChannels);
            int byteCount = checked(sampleCount * BytesPerSample);

            s16 = ArrayPool<short>.Shared.Rent(sampleCount);
            pcm = ArrayPool<float>.Shared.Rent(sampleCount);
            playBytes = ArrayPool<byte>.Shared.Rent(byteCount);

            Marshal.Copy(samples, s16, 0, sampleCount);
            const float invScale = 1.0f / 32768.0f;
            for (int i = 0; i < sampleCount; i++)
                pcm[i] = s16[i] * invScale;

            // 分支 2：仅在启用识别且未暂停时写入独立环形缓冲，保持原始 1.0x 音量（不受静音影响）。
            if (_captureEnabled && !_isPaused)
            {
                _recognitionBuffer.Write(pcm.AsSpan(0, sampleCount));
                _recognitionSignal.Set();
            }

            // 分支 1：最高优先级播放分支 — 先检查缓冲水位，超出上限时丢弃头部积压，防止音画漂移。
            var bufferedMs = provider.BufferedDuration.TotalMilliseconds;
            if (bufferedMs > _options.MaxBufferMs)
            {
                var overflowCount = Interlocked.Increment(ref _overflowCount);
                DrainExcessBacklog(provider, bufferedMs - _options.TargetBufferMs);
                AppLog.Warn($"[Audio] Format=FL32/{FixedSampleRate}/{FixedChannels} CallbackCount={Interlocked.Read(ref _callbackCount)} BufferMs={bufferedMs:F1} Overflows={overflowCount} Action=TrimmedTo{_options.TargetBufferMs}ms");
            }

            // 应用软件音量与静音到独立 byte[] 缓冲后送入 NAudio。
            var muted = _playbackMuted;
            var gain = Volatile.Read(ref _playbackGain);
            var outFloats = MemoryMarshal.Cast<byte, float>(playBytes.AsSpan(0, byteCount));
            if (muted || gain <= 0.0001f)
            {
                outFloats.Clear();
            }
            else if (Math.Abs(gain - 1.0f) < 0.001f)
            {
                pcm.AsSpan(0, sampleCount).CopyTo(outFloats);
            }
            else
            {
                for (int i = 0; i < sampleCount; i++)
                    outFloats[i] = Math.Clamp(pcm[i] * gain, -1.0f, 1.0f);
            }

            provider.AddSamples(playBytes, 0, byteCount);

            var cbCount = Interlocked.Increment(ref _callbackCount);
            if (cbCount % 250 == 1)
            {
                AppLog.Info($"[Audio] Format=FL32/{FixedSampleRate}/{FixedChannels} CallbackCount={cbCount} BufferMs={provider.BufferedDuration.TotalMilliseconds:F1} Overflows={Interlocked.Read(ref _overflowCount)}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] PlayCallback 异常", ex);
        }
        finally
        {
            if (s16 is not null)
                ArrayPool<short>.Shared.Return(s16);
            if (pcm is not null)
                ArrayPool<float>.Shared.Return(pcm);
            if (playBytes is not null)
                ArrayPool<byte>.Shared.Return(playBytes);
        }
    }

    private static void DrainExcessBacklog(BufferedWaveProvider provider, double excessMs)
    {
        if (excessMs <= 0)
            return;
        int bytesToDrop = (int)(excessMs * BytesPerMillisecond);
        bytesToDrop -= bytesToDrop % FrameAlignBytes;
        if (bytesToDrop <= 0)
            return;

        byte[] discard = ArrayPool<byte>.Shared.Rent(Math.Min(bytesToDrop, 32768));
        try
        {
            int remaining = bytesToDrop;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, discard.Length);
                int read = provider.Read(discard, 0, chunk);
                if (read <= 0)
                    break;
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(discard);
        }
    }

    private void OnAudioPause(IntPtr data, long pts)
    {
        try
        {
            _isPaused = true;
            _wasapiOut?.Pause();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Audio] PauseCallback 异常: {ex.Message}");
        }
    }

    private void OnAudioResume(IntPtr data, long pts)
    {
        try
        {
            _isPaused = false;
            _wasapiOut?.Play();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Audio] ResumeCallback 异常: {ex.Message}");
        }
    }

    private void OnAudioFlush(IntPtr data, long pts)
    {
        try
        {
            ClearBuffers();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Audio] FlushCallback 异常: {ex.Message}");
        }
    }

    private void OnAudioDrain(IntPtr data)
    {
        // BufferedWaveProvider.ReadFully = true naturally plays remaining buffered samples then outputs silence.
    }

    private void OnVolumeChanged(IntPtr data, float volume, bool mute)
    {
        Volatile.Write(ref _playbackGain, Math.Clamp(volume, 0f, 1.25f));
        _playbackMuted = mute;
    }

    private void CleanupAudioDevice()
    {
        _isAttached = false;
        var wasapi = _wasapiOut;
        _wasapiOut = null;
        if (wasapi is not null)
        {
            wasapi.PlaybackStopped -= OnWasapiPlaybackStopped;
            try { wasapi.Stop(); } catch { }
            try { wasapi.Dispose(); } catch { }
        }
        _waveProvider?.ClearBuffer();
        _waveProvider = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _captureEnabled = false;
        CleanupAudioDevice();
        _recognitionBuffer.Clear();
        _recognitionSignal.Dispose();
    }
}
