using IptvDesktop.Audio;
using NAudio.Wave;

namespace IptvDesktop.Tests.Subtitle;

public class AudioResamplerTests
{
    [Fact]
    public void ProcessStereo48kToMono16k_ProducesExactDownsampleRatioAndPreservesFrequency()
    {
        var resampler = new AudioResampler();

        // 1 second of 48kHz stereo: L = 1kHz sine (amp 0.8), R = 1kHz sine (amp 0.4) -> mono amp 0.6
        const int frames = 48000;
        const float freq = 1000f;
        var stereo = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float s = MathF.Sin(2f * MathF.PI * freq * i / 48000f);
            stereo[i * 2] = 0.8f * s;
            stereo[i * 2 + 1] = 0.4f * s;
        }

        // Feed in 20ms chunks to simulate real-time streaming
        var output = new List<float>(16500);
        const int chunkFloats = 960 * 2;
        for (int pos = 0; pos < stereo.Length; pos += chunkFloats)
        {
            int len = Math.Min(chunkFloats, stereo.Length - pos);
            output.AddRange(resampler.ProcessStereo48kToMono16k(stereo.AsSpan(pos, len)));
        }

        Assert.InRange(output.Count, 15800, 16100);

        // Skip initial 100 samples of filter ramp-up and verify amplitude ~0.6 & frequency ~1000Hz via zero crossings
        var steady = output.Skip(160).Take(14000).ToArray();
        float peak = steady.Max(MathF.Abs);
        Assert.InRange(peak, 0.50f, 0.65f);

        int risingCrossings = 0;
        for (int i = 1; i < steady.Length; i++)
        {
            if (steady[i - 1] <= 0f && steady[i] > 0f)
                risingCrossings++;
        }
        double durationSec = steady.Length / 16000.0;
        double measuredHz = risingCrossings / durationSec;
        Assert.InRange(measuredHz, 980.0, 1020.0);
    }

    [Fact]
    public void ExportResampledWav_ProducesValid16kMonoFloat32File()
    {
        var resampler = new AudioResampler();
        var stereo = new float[48000 * 2 / 2]; // 0.5s
        for (int i = 0; i < stereo.Length / 2; i++)
        {
            float s = 0.3f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f);
            stereo[i * 2] = s;
            stereo[i * 2 + 1] = s;
        }

        float[] mono16k = resampler.ProcessStereo48kToMono16k(stereo);
        var wavPath = Path.Combine(Path.GetTempPath(), $"iptv-stage2-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(16000, 1)))
            {
                writer.WriteSamples(mono16k, 0, mono16k.Length);
            }

            using var reader = new WaveFileReader(wavPath);
            Assert.Equal(16000, reader.WaveFormat.SampleRate);
            Assert.Equal(1, reader.WaveFormat.Channels);
            Assert.Equal(WaveFormatEncoding.IeeeFloat, reader.WaveFormat.Encoding);
            Assert.InRange(reader.TotalTime.TotalSeconds, 0.45, 0.55);
        }
        finally
        {
            try { File.Delete(wavPath); } catch { }
        }
    }
}
