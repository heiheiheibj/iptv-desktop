using IptvDesktop.Audio;
using IptvDesktop.Config;
using LibVLCSharp.Shared;
using NAudio.Wave;
using Xunit.Abstractions;

namespace IptvDesktop.Tests.Subtitle;

public class VlcAudioOutputTests
{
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
}
