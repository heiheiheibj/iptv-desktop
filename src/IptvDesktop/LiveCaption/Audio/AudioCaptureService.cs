using System.Diagnostics;
using System.Threading.Channels;
using IptvDesktop.LiveCaption.Infrastructure;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace IptvDesktop.LiveCaption.Audio;

/// <summary>WASAPI endpoint loopback capture. Callback thread only copies data into a bounded channel.</summary>
public sealed class AudioCaptureService : IDisposable
{
    private readonly WasapiLoopbackCapture _capture;
    private readonly AudioPipeline _pipeline;
    private readonly Channel<RawAudio> _queue;
    private readonly CancellationTokenSource _cts = new();
    private Task? _worker;
    private long _lastDataTicks;
    private int _blockCount;
    private bool _disposed;

    public AudioCaptureService(AudioPipeline pipeline, MMDevice? device = null)
    {
        _pipeline = pipeline;
        DeviceName = device?.FriendlyName ?? "default playback device";
        _capture = device == null ? new WasapiLoopbackCapture() : new WasapiLoopbackCapture(device);
        _queue = Channel.CreateBounded<RawAudio>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
    }

    public bool IsCapturing { get; private set; }
    public string DeviceName { get; private set; } = "";
    public long DroppedBlocks => _queue.Reader.Count == 0 ? 0 : _queue.Reader.Count;
    public event Action<string>? Error;

    public void RaiseError(string message) => Error?.Invoke(message);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsCapturing) return Task.CompletedTask;
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();
        IsCapturing = true;
        CaptionLog.Info($"WASAPI 采集启动：设备={DeviceName} 格式={_capture.WaveFormat}");
        _lastDataTicks = Stopwatch.GetTimestamp();
        _worker = Task.Run(() => PumpAsync(_cts.Token), _cts.Token);
        _ = Task.Run(() => MonitorAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsCapturing) return;
        IsCapturing = false;
        _cts.Cancel();
        try { _capture.StopRecording(); } catch { }
        if (_worker != null)
        {
            // ConfigureAwait(false) + 超时：避免调用方同步等待时与回 UI 上下文的 continuation 互等。
            try { await _worker.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); } catch { }
        }
        _queue.Writer.TryComplete();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!IsCapturing || e.BytesRecorded == 0) return;
        _lastDataTicks = Stopwatch.GetTimestamp();
        if (Interlocked.Increment(ref _blockCount) % 50 == 0)
            CaptionLog.Debug($"WASAPI 已收到 {_blockCount} 个音频块，每块 {e.BytesRecorded} 字节");
        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        _queue.Writer.TryWrite(new RawAudio(copy, _capture.WaveFormat, Stopwatch.GetTimestamp()));
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null) Error?.Invoke(e.Exception.Message);
        IsCapturing = false;
    }

    private async Task PumpAsync(CancellationToken token)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(token))
        {
            try { _pipeline.Process(item.Data, item.Format, item.Timestamp); }
            catch (Exception ex) { Error?.Invoke(ex.Message); }
        }
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && IsCapturing)
        {
            await Task.Delay(1000, token);
            double silenceSeconds = (Stopwatch.GetTimestamp() - _lastDataTicks) / (double)Stopwatch.Frequency;
            if (silenceSeconds > 3)
            {
                CaptionLog.Warn($"WASAPI 采集超过 3 秒无数据（累计 {_blockCount} 块），设备={DeviceName}");
                Error?.Invoke($"WASAPI 采集超过 3 秒无数据，可能设备断开或被独占");
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().Wait(TimeSpan.FromSeconds(8)); } catch { }
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _cts.Dispose();
        _capture.Dispose();
    }

    private sealed record RawAudio(byte[] Data, WaveFormat Format, long Timestamp);
}
