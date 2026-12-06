using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using IptvDesktop.Config;
using IptvDesktop.Services;
using LibVLCSharp.Shared;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace IptvDesktop.Audio;

/// <summary>
/// Takes over LibVLC 3.x audio output (fixed S16N->FL32/48000Hz/2ch), synchronizes playback
/// against LibVLC's <c>libvlc_clock()</c> using each block's presentation timestamp (<c>pts</c>)
/// and actual WASAPI buffer latency, and duplicates unscaled PCM to an isolated recognition buffer.
/// </summary>
public sealed class VlcAudioOutput : IDisposable
{
    public const int FixedSampleRate = 48000;
    public const int FixedChannels = 2;
    private const int BytesPerSample = sizeof(float);
    private const int FrameAlignBytes = FixedChannels * BytesPerSample; // 8 bytes per stereo float32 frame
    private const int WasapiLatencyMs = 50;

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

    // Keep native delegate referenced while attached.
    private LibVlcClockDelegate? _libVlcClockDelegate;
    private PtsSyncWaveProvider? _syncProvider;
    private WasapiOut? _wasapiOut;
    private volatile bool _isAttached;
    private volatile bool _isPaused;
    private volatile bool _captureEnabled;
    private volatile bool _playbackMuted;
    private volatile bool _explicitVolumeOwned;
    private float _playbackGain = 1.0f;
    private long _callbackCount;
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
    public long OverflowCount => _syncProvider?.OverflowCount ?? 0;
    public double BufferedMilliseconds => _syncProvider?.BufferedMilliseconds ?? 0;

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
        _explicitVolumeOwned = true;
        var gain = Math.Clamp(volumePercent / 100f, 0f, 1.25f);
        Volatile.Write(ref _playbackGain, gain);
        _playbackMuted = muted;
        _syncProvider?.SetVolumeState(gain, muted);
    }

    public void SetAudioSyncOffsetMs(int offsetMs)
    {
        int clamped = Math.Clamp(offsetMs, -5000, 5000);
        _options.AudioSyncOffsetMs = clamped;
        _syncProvider?.SetAudioSyncOffsetMs(clamped);
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        try
        {
            if (paused)
            {
                _syncProvider?.OnPause();
                _wasapiOut?.Pause();
            }
            else
            {
                _syncProvider?.OnResume();
                _wasapiOut?.Play();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Audio] 切换暂停状态失败 paused={paused}: {ex.Message}");
        }
    }

    public void ClearBuffers()
    {
        _syncProvider?.Clear();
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
            var clockProvider = ResolveLibVlcClock(out var clockDelegate, out bool usingLibVlcClock);
            _libVlcClockDelegate = clockDelegate;

            var provider = new PtsSyncWaveProvider(
                clockProvider,
                () => GetWasapiPositionSafe(_wasapiOut),
                () => GetWasapiAvgBytesSafe(_wasapiOut),
                maxQueuedMs: Math.Max(4500, _options.MaxBufferMs * 2),
                fallbackDownstreamMs: WasapiLatencyMs);

            provider.SetVolumeState(Volatile.Read(ref _playbackGain), _playbackMuted);
            provider.SetAudioSyncOffsetMs(_options.AudioSyncOffsetMs);

            var wasapi = InitWasapiWithFallbackResampler(provider);
            _wasapiOut = wasapi;
            wasapi.PlaybackStopped += OnWasapiPlaybackStopped;
            wasapi.Play();

            _syncProvider = provider;

            // LibVLC 3.0.x 的 libamem_plugin 仅支持 S16N（16 位有符号整数 PCM）；若传 FL32 会静默回退为 S16N
            // 导致样本缓冲区只有一半大小而越界崩溃。因此在回调边界固定 S16N/48000/2，再在托管侧无损转成 Float32。
            player.SetAudioFormat("S16N", FixedSampleRate, FixedChannels);
            player.SetAudioCallbacks(_playCb, _pauseCb, _resumeCb, _flushCb, _drainCb);
            player.SetVolumeCallback(_volumeCb);

            _isAttached = true;
            AppLog.Info(
                $"[Audio] Attached Input=S16N/{FixedSampleRate}/{FixedChannels} Output=FL32/{FixedSampleRate}/{FixedChannels} " +
                $"Clock={(usingLibVlcClock ? "libvlc_clock" : "stopwatch-fallback")} WasapiLatencyMs={WasapiLatencyMs} " +
                $"OffsetMs={_options.AudioSyncOffsetMs} DeviceOut={wasapi.OutputWaveFormat.SampleRate}Hz/{wasapi.OutputWaveFormat.Channels}ch");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] NAudio WASAPI 初始化失败，保留 LibVLC 原生音频输出", ex);
            CleanupAudioDevice();
            return false;
        }
    }

    private static long GetWasapiPositionSafe(WasapiOut? wasapi)
    {
        if (wasapi is null)
            return 0;
        try
        {
            return wasapi.GetPosition();
        }
        catch
        {
            return 0;
        }
    }

    private static int GetWasapiAvgBytesSafe(WasapiOut? wasapi)
    {
        if (wasapi is null)
            return 0;
        try
        {
            return wasapi.OutputWaveFormat.AverageBytesPerSecond;
        }
        catch
        {
            return 0;
        }
    }

    private static Func<long> ResolveLibVlcClock(out LibVlcClockDelegate? clockDelegate, out bool usingLibVlcClock)
    {
        var module = NativeMethods.GetModuleHandle("libvlc.dll");
        if (module != IntPtr.Zero && NativeLibrary.TryGetExport(module, "libvlc_clock", out var exportPtr))
        {
            var fn = Marshal.GetDelegateForFunctionPointer<LibVlcClockDelegate>(exportPtr);
            clockDelegate = fn;
            usingLibVlcClock = true;
            return () => fn();
        }

        clockDelegate = null;
        usingLibVlcClock = false;
        AppLog.Warn("[Audio] 未找到 libvlc_clock 导出，降级为高精度 Stopwatch 时钟");
        return () => (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
    }

    private static WasapiOut InitWasapiWithFallbackResampler(IWaveProvider provider)
    {
        var wasapi = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: WasapiLatencyMs);
        // NAudio 的 Init() 会在抛出异常前把 OutputWaveFormat 覆盖为 provider.WaveFormat，必须在 Init 前先读取设备原生格式。
        var targetFormat = wasapi.OutputWaveFormat;
        try
        {
            wasapi.Init(provider);
            return wasapi;
        }
        catch (Exception directEx)
        {
            wasapi.Dispose();
            AppLog.Warn($"[Audio] 声卡不直接接受 FL32/48000/2 ({directEx.Message})，启用播放侧内部适配 -> {targetFormat.SampleRate}Hz/{targetFormat.Channels}ch");

            var fallbackWasapi = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: WasapiLatencyMs);
            try
            {
                ISampleProvider sampleProvider = provider.ToSampleProvider();
                if (targetFormat.Channels == 1 && sampleProvider.WaveFormat.Channels == 2)
                    sampleProvider = new StereoToMonoSampleProvider(sampleProvider);
                else if (targetFormat.Channels == 2 && sampleProvider.WaveFormat.Channels == 1)
                    sampleProvider = new MonoToStereoSampleProvider(sampleProvider);

                if (sampleProvider.WaveFormat.SampleRate != targetFormat.SampleRate)
                    sampleProvider = new WdlResamplingSampleProvider(sampleProvider, targetFormat.SampleRate);

                fallbackWasapi.Init(sampleProvider);
                return fallbackWasapi;
            }
            catch
            {
                fallbackWasapi.Dispose();
                throw;
            }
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

        var provider = _syncProvider;
        if (provider is null)
            return;

        short[]? s16 = null;
        float[]? pcm = null;
        try
        {
            int sampleCount = checked((int)count * FixedChannels);
            s16 = ArrayPool<short>.Shared.Rent(sampleCount);
            pcm = ArrayPool<float>.Shared.Rent(sampleCount);

            Marshal.Copy(samples, s16, 0, sampleCount);
            const float invScale = 1.0f / 32768.0f;
            for (int i = 0; i < sampleCount; i++)
                pcm[i] = s16[i] * invScale;

            var span = pcm.AsSpan(0, sampleCount);

            // 分支 2：仅在启用识别且未暂停时写入独立环形缓冲，保持原始 1.0x 音量（不受静音影响）。
            if (_captureEnabled && !_isPaused)
            {
                _recognitionBuffer.Write(span);
                _recognitionSignal.Set();
            }

            // 分支 1：最高优先级播放分支 — 按 LibVLC pts 入队，由 WASAPI 拉取侧按 libvlc_clock() 精确对齐输出。
            provider.Enqueue(span, pts);

            var cbCount = Interlocked.Increment(ref _callbackCount);
            if (cbCount % 250 == 1)
            {
                var snap = provider.GetDiagnostics();
                AppLog.Info(
                    $"[Audio] Format=FL32/{FixedSampleRate}/{FixedChannels} CallbackCount={cbCount} " +
                    $"QueueMs={snap.QueuedMs:F1} SyncDeltaMs={snap.LastDeltaMs:F1} DownMs={snap.LastDownstreamMs:F1} " +
                    $"Resyncs={snap.ResyncCount} Overflows={snap.OverflowCount}");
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
        }
    }

    private void OnAudioPause(IntPtr data, long pts)
    {
        try
        {
            _isPaused = true;
            _syncProvider?.OnPause();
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
            _syncProvider?.OnResume();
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
        // PtsSyncWaveProvider naturally drains remaining queued frames and then outputs silence.
    }

    private void OnVolumeChanged(IntPtr data, float volume, bool mute)
    {
        if (_explicitVolumeOwned)
            return;
        var gain = Math.Clamp(volume, 0f, 1.25f);
        Volatile.Write(ref _playbackGain, gain);
        _playbackMuted = mute;
        _syncProvider?.SetVolumeState(gain, mute);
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
        _syncProvider?.Clear();
        _syncProvider = null;
        _libVlcClockDelegate = null;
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

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long LibVlcClockDelegate();

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);
    }

    internal readonly record struct SyncDiagnostics(
        double QueuedMs,
        double LastDeltaMs,
        double LastDownstreamMs,
        long ResyncCount,
        long OverflowCount);

    /// <summary>
    /// PTS-synchronized pull-side audio provider. Holds LibVLC's pre-decoded lookahead (typically ~2000ms)
    /// without truncating the head, and aligns speaker output to <c>libvlc_clock() + downstreamDelayUs</c>.
    /// </summary>
    internal sealed class PtsSyncWaveProvider : IWaveProvider
    {
        private const long StartupLagDropUs = 15_000;
        private const long SteadyLagDropUs = 80_000;
        private const long SteadyLeadWaitUs = 100_000;
        private const long DriftEnterUs = 18_000;
        private const long DriftExitUs = 6_000;
        private const double SlowRate = 0.995;
        private const double FastRate = 1.005;

        private readonly Func<long> _clockUs;
        private readonly Func<long> _getWasapiPosBytes;
        private readonly Func<int> _getWasapiAvgBytesPerSec;
        private readonly int _maxQueuedFrames;
        private readonly long _fallbackDownstreamUs;
        private readonly object _gate = new();
        private readonly Queue<AudioChunk> _queue = new();

        private int _queuedFrames;
        private long _totalFramesOutput;
        private long _lastEnqueuedEndPtsUs;
        private long _pausedAtClockUs;
        private bool _isPlayingAudio;
        private bool _hasSmoothedDelta;
        private double _smoothedDeltaUs;
        private int _driftMode; // -1 = speed up (1.005x), 0 = 1:1, +1 = slow down (0.995x)
        private double _fracPos;
        private float _playbackGain = 1.0f;
        private volatile bool _playbackMuted;
        private int _audioSyncOffsetMs;
        private long _overflowCount;
        private long _resyncCount;
        private double _lastDeltaMs;
        private double _lastDownstreamMs;

        public PtsSyncWaveProvider(
            Func<long> clockUs,
            Func<long> getWasapiPosBytes,
            Func<int> getWasapiAvgBytesPerSec,
            int maxQueuedMs = 4500,
            int fallbackDownstreamMs = 50)
        {
            _clockUs = clockUs ?? throw new ArgumentNullException(nameof(clockUs));
            _getWasapiPosBytes = getWasapiPosBytes ?? throw new ArgumentNullException(nameof(getWasapiPosBytes));
            _getWasapiAvgBytesPerSec = getWasapiAvgBytesPerSec ?? throw new ArgumentNullException(nameof(getWasapiAvgBytesPerSec));
            _maxQueuedFrames = Math.Max(FixedSampleRate * 2, FixedSampleRate * Math.Max(2000, maxQueuedMs) / 1000);
            _fallbackDownstreamUs = Math.Max(0, fallbackDownstreamMs) * 1000L;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(FixedSampleRate, FixedChannels);
        }

        public WaveFormat WaveFormat { get; }

        public long OverflowCount => Interlocked.Read(ref _overflowCount);
        public long ResyncCount => Interlocked.Read(ref _resyncCount);

        public double BufferedMilliseconds
        {
            get
            {
                lock (_gate)
                    return _queuedFrames * 1000.0 / FixedSampleRate;
            }
        }

        public void SetVolumeState(float gain, bool muted)
        {
            Volatile.Write(ref _playbackGain, Math.Clamp(gain, 0f, 1.25f));
            _playbackMuted = muted;
        }

        public void SetAudioSyncOffsetMs(int offsetMs)
        {
            Volatile.Write(ref _audioSyncOffsetMs, Math.Clamp(offsetMs, -5000, 5000));
        }

        public SyncDiagnostics GetDiagnostics()
        {
            lock (_gate)
            {
                return new SyncDiagnostics(
                    _queuedFrames * 1000.0 / FixedSampleRate,
                    _lastDeltaMs,
                    _lastDownstreamMs,
                    Interlocked.Read(ref _resyncCount),
                    Interlocked.Read(ref _overflowCount));
            }
        }

        public void Enqueue(ReadOnlySpan<float> interleavedSamples, long startPtsUs)
        {
            int frames = interleavedSamples.Length / FixedChannels;
            if (frames <= 0)
                return;

            var buf = ArrayPool<float>.Shared.Rent(frames * FixedChannels);
            interleavedSamples[..(frames * FixedChannels)].CopyTo(buf);

            lock (_gate)
            {
                if (startPtsUs <= 0)
                    startPtsUs = _lastEnqueuedEndPtsUs > 0 ? _lastEnqueuedEndPtsUs : _clockUs();

                _lastEnqueuedEndPtsUs = startPtsUs + FramesToUs(frames);

                bool trimmed = false;
                while (_queuedFrames + frames > _maxQueuedFrames && _queue.Count > 0)
                {
                    var dropped = _queue.Dequeue();
                    _queuedFrames -= dropped.RemainingFrames;
                    ArrayPool<float>.Shared.Return(dropped.Samples);
                    trimmed = true;
                }
                if (trimmed)
                    Interlocked.Increment(ref _overflowCount);

                _queue.Enqueue(new AudioChunk(buf, frames, startPtsUs));
                _queuedFrames += frames;
            }
        }

        public void OnPause()
        {
            lock (_gate)
            {
                if (_pausedAtClockUs == 0)
                    _pausedAtClockUs = _clockUs();
            }
        }

        public void OnResume()
        {
            lock (_gate)
            {
                if (_pausedAtClockUs > 0)
                {
                    long pauseDurationUs = Math.Max(0, _clockUs() - _pausedAtClockUs);
                    if (pauseDurationUs > 0)
                    {
                        foreach (var chunk in _queue)
                            chunk.StartPtsUs += pauseDurationUs;
                        if (_lastEnqueuedEndPtsUs > 0)
                            _lastEnqueuedEndPtsUs += pauseDurationUs;
                    }
                    _pausedAtClockUs = 0;
                }
                _hasSmoothedDelta = false;
                _driftMode = 0;
                _fracPos = 0;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                while (_queue.Count > 0)
                    ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
                _queuedFrames = 0;
                _lastEnqueuedEndPtsUs = 0;
                _pausedAtClockUs = 0;
                _isPlayingAudio = false;
                _hasSmoothedDelta = false;
                _smoothedDeltaUs = 0;
                _driftMode = 0;
                _fracPos = 0;
                _lastDeltaMs = 0;
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int alignedBytes = count - (count % FrameAlignBytes);
            int framesRequested = alignedBytes / FrameAlignBytes;
            if (framesRequested <= 0)
                return 0;

            var dest = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, alignedBytes));
            long nowUs = _clockUs();
            long userOffsetUs = Volatile.Read(ref _audioSyncOffsetMs) * 1000L;

            lock (_gate)
            {
                long downstreamDelayUs = GetDownstreamDelayUsLocked();
                _lastDownstreamMs = downstreamDelayUs / 1000.0;
                _totalFramesOutput += framesRequested;

                long targetPtsUs = nowUs + downstreamDelayUs - userOffsetUs;

                if (_queue.Count == 0)
                {
                    dest.Clear();
                    ResetSyncTrackingLocked();
                    return alignedBytes;
                }

                long headPtsUs = _queue.Peek().CurrentPtsUs + (_fracPos > 0 ? FramesToUs(_fracPos) : 0);
                long deltaUs = headPtsUs - targetPtsUs;
                _lastDeltaMs = deltaUs / 1000.0;

                int outFrames = 0;

                if (!_isPlayingAudio)
                {
                    if (deltaUs > 0)
                    {
                        long reqUs = FramesToUs(framesRequested);
                        if (deltaUs >= reqUs)
                        {
                            dest.Clear();
                            return alignedBytes;
                        }

                        int silenceFrames = (int)Math.Clamp(UsToFrames(deltaUs), 0, framesRequested);
                        if (silenceFrames > 0)
                        {
                            dest[..(silenceFrames * FixedChannels)].Clear();
                            outFrames += silenceFrames;
                        }
                    }
                    else if (deltaUs < -StartupLagDropUs)
                    {
                        DiscardLaggingUntilPtsLocked(targetPtsUs);
                        Interlocked.Increment(ref _resyncCount);
                    }

                    _isPlayingAudio = _queue.Count > 0;
                    _hasSmoothedDelta = false;
                    _driftMode = 0;
                    _fracPos = 0;
                }
                else if (deltaUs < -SteadyLagDropUs)
                {
                    DiscardLaggingUntilPtsLocked(targetPtsUs);
                    Interlocked.Increment(ref _resyncCount);
                    _isPlayingAudio = _queue.Count > 0;
                    _hasSmoothedDelta = false;
                    _driftMode = 0;
                    _fracPos = 0;
                }
                else if (deltaUs > SteadyLeadWaitUs)
                {
                    long reqUs = FramesToUs(framesRequested);
                    if (deltaUs >= reqUs)
                    {
                        dest.Clear();
                        _hasSmoothedDelta = false;
                        _driftMode = 0;
                        _fracPos = 0;
                        return alignedBytes;
                    }

                    int silenceFrames = (int)Math.Clamp(UsToFrames(deltaUs), 0, framesRequested);
                    if (silenceFrames > 0)
                    {
                        dest[..(silenceFrames * FixedChannels)].Clear();
                        outFrames += silenceFrames;
                    }
                    Interlocked.Increment(ref _resyncCount);
                    _hasSmoothedDelta = false;
                    _driftMode = 0;
                    _fracPos = 0;
                }
                else
                {
                    UpdateDriftModeLocked(deltaUs);
                }

                if (_driftMode == 0 || outFrames > 0)
                {
                    outFrames = CopyDirectWithGapCheckLocked(dest, outFrames, framesRequested, targetPtsUs);
                }
                else
                {
                    outFrames = CopyResampledLocked(dest, outFrames, framesRequested, targetPtsUs);
                }

                if (outFrames < framesRequested)
                {
                    dest[(outFrames * FixedChannels)..].Clear();
                    _isPlayingAudio = false;
                    _hasSmoothedDelta = false;
                    _driftMode = 0;
                    _fracPos = 0;
                }
            }

            ApplyGainAndMute(dest);
            return alignedBytes;
        }

        private void ResetSyncTrackingLocked()
        {
            _isPlayingAudio = false;
            _hasSmoothedDelta = false;
            _smoothedDeltaUs = 0;
            _driftMode = 0;
            _fracPos = 0;
        }

        private void UpdateDriftModeLocked(long deltaUs)
        {
            _smoothedDeltaUs = _hasSmoothedDelta
                ? (_smoothedDeltaUs * 0.96 + deltaUs * 0.04)
                : deltaUs;
            _hasSmoothedDelta = true;

            if (_driftMode == 0)
            {
                if (_smoothedDeltaUs > DriftEnterUs)
                {
                    _driftMode = 1;
                    _fracPos = 0;
                }
                else if (_smoothedDeltaUs < -DriftEnterUs)
                {
                    _driftMode = -1;
                    _fracPos = 0;
                }
            }
            else
            {
                if (Math.Abs(_smoothedDeltaUs) <= DriftExitUs)
                {
                    _driftMode = 0;
                    _fracPos = 0;
                }
                else if (_driftMode == 1 && _smoothedDeltaUs < -DriftExitUs * 2)
                {
                    _driftMode = -1;
                    _fracPos = 0;
                }
                else if (_driftMode == -1 && _smoothedDeltaUs > DriftExitUs * 2)
                {
                    _driftMode = 1;
                    _fracPos = 0;
                }
            }
        }

        private int CopyDirectWithGapCheckLocked(Span<float> dest, int outFrames, int framesRequested, long baseTargetPtsUs)
        {
            while (outFrames < framesRequested && _queue.Count > 0)
            {
                var head = _queue.Peek();
                long expectedPtsUs = baseTargetPtsUs + FramesToUs(outFrames);
                long chunkDeltaUs = head.CurrentPtsUs - expectedPtsUs;
                if (outFrames > 0 && chunkDeltaUs > SteadyLeadWaitUs)
                    break;
                if (outFrames > 0 && chunkDeltaUs < -SteadyLagDropUs)
                {
                    DiscardLaggingUntilPtsLocked(expectedPtsUs);
                    Interlocked.Increment(ref _resyncCount);
                    continue;
                }

                int take = Math.Min(framesRequested - outFrames, head.RemainingFrames);
                head.Samples.AsSpan(head.FrameOffset * FixedChannels, take * FixedChannels)
                    .CopyTo(dest.Slice(outFrames * FixedChannels, take * FixedChannels));
                head.FrameOffset += take;
                _queuedFrames -= take;
                outFrames += take;
                if (head.RemainingFrames == 0)
                    ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
            }

            return outFrames;
        }

        private int CopyResampledLocked(Span<float> dest, int outFrames, int framesRequested, long baseTargetPtsUs)
        {
            double rate = _driftMode > 0 ? SlowRate : FastRate;
            while (outFrames < framesRequested && _queue.Count > 0)
            {
                if (!TryPeekFirstTwoFramesLocked(out float l0, out float r0, out float l1, out float r1))
                    break;

                float frac = (float)_fracPos;
                int dstIdx = outFrames * FixedChannels;
                dest[dstIdx] = l0 + (l1 - l0) * frac;
                dest[dstIdx + 1] = r0 + (r1 - r0) * frac;
                outFrames++;

                _fracPos += rate;
                int consume = (int)Math.Floor(_fracPos);
                if (consume > 0)
                {
                    DiscardFramesLocked(consume);
                    _fracPos -= consume;

                    if (_queue.Count > 0)
                    {
                        long expectedNextPtsUs = baseTargetPtsUs + FramesToUs(outFrames);
                        if (_queue.Peek().CurrentPtsUs - expectedNextPtsUs > SteadyLeadWaitUs)
                            break;
                    }
                }
            }

            return outFrames;
        }

        private bool TryPeekFirstTwoFramesLocked(out float l0, out float r0, out float l1, out float r1)
        {
            l0 = r0 = l1 = r1 = 0;
            if (_queue.Count == 0)
                return false;

            using var e = _queue.GetEnumerator();
            e.MoveNext();
            var first = e.Current;
            int idx0 = first.FrameOffset * FixedChannels;
            l0 = first.Samples[idx0];
            r0 = first.Samples[idx0 + 1];

            if (first.RemainingFrames >= 2)
            {
                l1 = first.Samples[idx0 + 2];
                r1 = first.Samples[idx0 + 3];
            }
            else if (e.MoveNext())
            {
                var second = e.Current;
                int idx1 = second.FrameOffset * FixedChannels;
                l1 = second.Samples[idx1];
                r1 = second.Samples[idx1 + 1];
            }
            else
            {
                l1 = l0;
                r1 = r0;
            }

            return true;
        }

        private int DiscardLaggingUntilPtsLocked(long targetPtsUs)
        {
            int totalDropped = 0;
            while (_queue.Count > 0)
            {
                var head = _queue.Peek();
                long lagUs = targetPtsUs - head.CurrentPtsUs;
                if (lagUs <= 0)
                    break;

                long framesBehind = UsToFrames(lagUs);
                if (framesBehind <= 0)
                    break;

                int drop = (int)Math.Min(framesBehind, head.RemainingFrames);
                head.FrameOffset += drop;
                _queuedFrames -= drop;
                totalDropped += drop;
                if (head.RemainingFrames == 0)
                    ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
            }
            return totalDropped;
        }

        private int DiscardFramesLocked(long framesToDrop)
        {
            int totalDropped = 0;
            while (framesToDrop > 0 && _queue.Count > 0)
            {
                var head = _queue.Peek();
                int drop = (int)Math.Min(framesToDrop, head.RemainingFrames);
                head.FrameOffset += drop;
                _queuedFrames -= drop;
                framesToDrop -= drop;
                totalDropped += drop;
                if (head.RemainingFrames == 0)
                    ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
            }
            return totalDropped;
        }

        private long GetDownstreamDelayUsLocked()
        {
            int avgBytes = _getWasapiAvgBytesPerSec();
            if (avgBytes <= 0)
                return _fallbackDownstreamUs;

            double writtenSec = _totalFramesOutput / (double)FixedSampleRate;
            double playedSec = _getWasapiPosBytes() / (double)avgBytes;
            long us = (long)((writtenSec - playedSec) * 1_000_000.0);
            return Math.Clamp(us, 0, 500_000);
        }

        private void ApplyGainAndMute(Span<float> dest)
        {
            if (_playbackMuted)
            {
                dest.Clear();
                return;
            }

            float gain = Volatile.Read(ref _playbackGain);
            if (gain <= 0.0001f)
            {
                dest.Clear();
                return;
            }

            if (Math.Abs(gain - 1.0f) < 0.001f)
                return;

            for (int i = 0; i < dest.Length; i++)
                dest[i] = Math.Clamp(dest[i] * gain, -1.0f, 1.0f);
        }

        private static long FramesToUs(double frames) => (long)Math.Round(frames * 1_000_000.0 / FixedSampleRate);
        private static long UsToFrames(long us) => (long)Math.Round(us * FixedSampleRate / 1_000_000.0);

        private sealed class AudioChunk(float[] samples, int totalFrames, long startPtsUs)
        {
            public float[] Samples { get; } = samples;
            public int TotalFrames { get; } = totalFrames;
            public long StartPtsUs { get; set; } = startPtsUs;
            public int FrameOffset { get; set; }
            public int RemainingFrames => TotalFrames - FrameOffset;
            public long CurrentPtsUs => StartPtsUs + FramesToUs(FrameOffset);
        }
    }
}
