using IptvDesktop.Audio;
using IptvDesktop.Config;
using LibVLCSharp.Shared;
using NAudio.Wave;
using Xunit.Abstractions;

namespace IptvDesktop.Tests.Subtitle;

public class VlcAudioOutputTests
{
    private const int SampleRate = VlcAudioOutput.FixedSampleRate;
    private const int Channels = VlcAudioOutput.FixedChannels;
    private const int BytesPerFrame = Channels * sizeof(float);

    private readonly ITestOutputHelper _output;

    public VlcAudioOutputTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void LibVlcAudioCallback_DeliversPcmToVlcAudioOutput_AndRespectsCaptureToggle()
    {
        var vlcDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "vendor", "vlc"));
        if (!File.Exists(Path.Combine(vlcDir, "libvlc.dll")))
            return;

        var pluginDir = Path.Combine(vlcDir, "plugins");
        if (Directory.Exists(pluginDir))
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", pluginDir);
        Core.Initialize(vlcDir);

        var tempWav = Path.Combine(Path.GetTempPath(), $"iptv-stage1-{Guid.NewGuid():N}.wav");
        try
        {
            var fmt = new WaveFormat(44100, 16, 2);
            using (var writer = new WaveFileWriter(tempWav, fmt))
            {
                var samples = new float[44100 * 2 * 4 / 5];
                for (int i = 0; i < samples.Length / 2; i++)
                {
                    float v = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 44100f);
                    samples[i * 2] = v;
                    samples[i * 2 + 1] = v;
                }
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var options = new SubtitleOptions.AudioOptions();
            using var libVlc = new LibVLC("--no-video-title-show");
            using var player = new MediaPlayer(libVlc);
            using var audioOutput = new VlcAudioOutput(options);

            bool attached = audioOutput.TryAttach(player);
            if (!attached)
                return;

            audioOutput.SetVolumeState(0, muted: true);
            audioOutput.CaptureEnabled = true;

            using var media = new Media(libVlc, tempWav, FromType.FromPath);
            player.Media = media;
            player.Play();

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && (audioOutput.CallbackCount == 0 || audioOutput.RecognitionBuffer.Count == 0))
            {
                Thread.Sleep(50);
            }

            _output.WriteLine($"CallbackCount={audioOutput.CallbackCount}, BufferMs={audioOutput.BufferedMilliseconds:F1}, RecogCount={audioOutput.RecognitionBuffer.Count}, Overflows={audioOutput.OverflowCount}");
            Assert.True(audioOutput.CallbackCount > 0, "Expected LibVLC PlayCallback to be invoked.");
            Assert.True(audioOutput.RecognitionBuffer.Count > 0, "Expected unmuted PCM in RecognitionBuffer while playback is muted.");
            Assert.Equal(0, audioOutput.OverflowCount);

            var peek = new float[Math.Min(1024, audioOutput.RecognitionBuffer.Count)];
            int read = audioOutput.RecognitionBuffer.Read(peek, 0, peek.Length);
            Assert.True(read > 0);
            Assert.Contains(peek.Take(read), s => MathF.Abs(s) > 0.01f);

            player.Stop();
            // Flush callback on Stop clears buffers
            Assert.Equal(0, audioOutput.RecognitionBuffer.Count);
        }
        finally
        {
            try { File.Delete(tempWav); } catch { }
        }
    }

    [Fact]
    public void PtsSyncWaveProvider_WaitsUntilPtsAndAlignsFirstSample()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        // Enqueue 100ms of marker audio starting at PTS = 1,200,000us (200ms in the future)
        provider.Enqueue(CreateConstantStereo(frames: 4800, value: 0.5f), startPtsUs: 1_200_000);

        // First 10ms read at clock=1,000,000 (downstream=0): delta = +200ms -> must output pure silence
        var buf = new byte[480 * BytesPerFrame];
        provider.Read(buf, 0, buf.Length);
        Assert.All(ReadFloats(buf), v => Assert.Equal(0f, v));

        // Advance clock + hardware playback by 195ms (so downstream delay stays 0ms, delta = +5ms)
        clockUs = 1_195_000;
        playedFrames = 480;
        provider.Read(buf, 0, buf.Length);
        var floats = ReadFloats(buf);

        // First 240 frames (5ms) should be silence, remaining 240 frames should be 0.5f
        Assert.Equal(0f, floats[0]);
        Assert.Equal(0f, floats[239 * Channels]);
        Assert.Equal(0.5f, floats[240 * Channels], 3);
        Assert.Equal(0.5f, floats[^1], 3);
    }

    [Fact]
    public void PtsSyncWaveProvider_DropsLaggingHeadFramesWhenBehind()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        // Enqueue 300ms of tagged blocks (0.1 at 0..100ms, 0.2 at 100..200ms, 0.3 at 200..300ms)
        provider.Enqueue(CreateConstantStereo(4800, 0.1f), 1_000_000);
        provider.Enqueue(CreateConstantStereo(4800, 0.2f), 1_100_000);
        provider.Enqueue(CreateConstantStereo(4800, 0.3f), 1_200_000);

        // Clock jumps forward by 150ms -> first block (0.1) + half of second block (0.2) are stale
        clockUs = 1_150_000;
        var buf = new byte[480 * BytesPerFrame];
        provider.Read(buf, 0, buf.Length);
        var floats = ReadFloats(buf);

        Assert.Equal(0.2f, floats[0], 3);
        Assert.True(provider.ResyncCount >= 1);
    }

    [Fact]
    public void PtsSyncWaveProvider_PauseAndResume_PreservesSyncWithoutDroppingQueue()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        provider.Enqueue(CreateConstantStereo(4800, 0.4f), 1_000_000);

        var buf = new byte[480 * BytesPerFrame];
        provider.Read(buf, 0, buf.Length); // consumes 10ms (head now at 1,010,000)
        Assert.Equal(0.4f, ReadFloats(buf)[0], 3);

        // Pause at t=1,010,000 for 5 seconds
        clockUs = 1_010_000;
        playedFrames = 480;
        provider.OnPause();

        clockUs += 5_000_000;
        provider.OnResume();

        // After resume, remaining 90ms of queued audio must still play (not be dropped as 5s late)
        provider.Read(buf, 0, buf.Length);
        Assert.Equal(0.4f, ReadFloats(buf)[0], 3);
        Assert.Equal(0, provider.ResyncCount);
    }

    [Fact]
    public void PtsSyncWaveProvider_AppliesAudioSyncOffsetMs()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        // Positive offset (+100ms) delays audio: block at PTS=1,000,000 should play at clock=1,100,000
        provider.SetAudioSyncOffsetMs(100);
        provider.Enqueue(CreateConstantStereo(4800, 0.7f), 1_000_000);

        var buf = new byte[480 * BytesPerFrame];
        provider.Read(buf, 0, buf.Length);
        Assert.All(ReadFloats(buf), v => Assert.Equal(0f, v));

        clockUs = 1_100_000;
        playedFrames = 480;
        provider.Read(buf, 0, buf.Length);
        Assert.Equal(0.7f, ReadFloats(buf)[0], 3);
    }

    [Fact]
    public void PtsSyncWaveProvider_DriftCorrection_ConvergesTowardZeroWithoutResync()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        // Prime playback in sync at t=1,000,000 so _isPlayingAudio becomes true
        provider.Enqueue(CreateConstantStereo(480, 0.1f), 1_000_000);
        var buf = new byte[480 * BytesPerFrame];
        provider.Read(buf, 0, buf.Length);
        clockUs += 10_000;
        playedFrames += 480;

        // Next block arrives 28ms ahead of clock (+28ms steady drift inside 100ms window)
        int totalFrames = SampleRate * 10;
        var ramp = new float[totalFrames * Channels];
        for (int i = 0; i < totalFrames; i++)
        {
            float v = 0.25f * MathF.Sin(2f * MathF.PI * 220f * i / SampleRate);
            ramp[i * 2] = v;
            ramp[i * 2 + 1] = v;
        }
        provider.Enqueue(ramp, clockUs + 28_000);

        for (int step = 0; step < 650; step++) // 6.5 seconds
        {
            provider.Read(buf, 0, buf.Length);
            clockUs += 10_000;
            playedFrames += 480;
        }

        var diag = provider.GetDiagnostics();
        _output.WriteLine($"After drift convergence: DeltaMs={diag.LastDeltaMs:F2}, Resyncs={diag.ResyncCount}");
        Assert.True(Math.Abs(diag.LastDeltaMs) < 10.0, $"Expected drift to converge <10ms, actual {diag.LastDeltaMs:F2}ms");
        Assert.Equal(0, diag.ResyncCount);
    }

    [Fact]
    public void PtsSyncWaveProvider_Clear_ResetsQueueWhilePreservingDownstreamAccounting()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        // Simulate 50ms already buffered downstream inside WASAPI
        var buf = new byte[2400 * BytesPerFrame];
        provider.Read(buf, 0, buf.Length); // totalFramesOutput=2400, played=0 => 50ms downstream

        provider.Enqueue(CreateConstantStereo(4800, 0.2f), 1_050_000);
        provider.Clear();
        Assert.Equal(0, provider.BufferedMilliseconds);

        // New channel enqueues audio for PTS = clock + 50ms (exact downstream latency)
        provider.Enqueue(CreateConstantStereo(4800, 0.9f), 1_050_000);
        var readBuf = new byte[480 * BytesPerFrame];
        provider.Read(readBuf, 0, readBuf.Length);

        var diag = provider.GetDiagnostics();
        Assert.InRange(diag.LastDownstreamMs, 49.0, 51.0);
        Assert.InRange(diag.LastDeltaMs, -1.0, 1.0);
        Assert.Equal(0.9f, ReadFloats(readBuf)[0], 3);
    }

    [Fact]
    public void PtsSyncWaveProvider_RechecksFutureGapAfterDiscardingStaleMidReadChunk()
    {
        long clockUs = 1_000_000;
        long playedFrames = 0;
        const int avgBytesPerSec = SampleRate * BytesPerFrame;

        var provider = new VlcAudioOutput.PtsSyncWaveProvider(
            () => clockUs,
            () => playedFrames * BytesPerFrame,
            () => avgBytesPerSec,
            fallbackDownstreamMs: 0);

        // Chunk 1: 5ms at PTS=1,000,000
        // Chunk 2: 10ms stale chunk at PTS=800,000 (will be dropped after chunk 1)
        // Chunk 3: 20ms future chunk at PTS=1,300,000 (+295ms in future -> must wait, not copy into remainder of this read)
        provider.Enqueue(CreateConstantStereo(240, 0.25f), 1_000_000);
        provider.Enqueue(CreateConstantStereo(480, 0.50f), 800_000);
        provider.Enqueue(CreateConstantStereo(960, 0.75f), 1_300_000);

        var buf = new byte[480 * BytesPerFrame]; // 10ms read
        provider.Read(buf, 0, buf.Length);
        var floats = ReadFloats(buf);

        // First 5ms (240 frames) is chunk 1 (0.25f), remaining 5ms must be silence (chunk 3 preserved)
        Assert.Equal(0.25f, floats[0], 3);
        Assert.Equal(0.25f, floats[239 * Channels], 3);
        Assert.Equal(0f, floats[240 * Channels]);
        Assert.Equal(0f, floats[^1]);
        Assert.Equal(20.0, provider.BufferedMilliseconds, 1);
    }

    private static float[] CreateConstantStereo(int frames, float value)
    {
        var data = new float[frames * Channels];
        Array.Fill(data, value);
        return data;
    }

    private static float[] ReadFloats(byte[] bytes)
    {
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }
}
