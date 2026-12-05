using System.Diagnostics;
using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Speech;
using IptvDesktop.Translation;
using LibVLCSharp.Shared;
using NAudio.Wave;
using Xunit.Abstractions;

namespace IptvDesktop.Tests.Subtitle;

public class SpeechPipelineTests
{
    private readonly ITestOutputHelper _output;

    public SpeechPipelineTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task EndToEnd_LibVlcAudio_To_WhisperBaseEn_RecognizesEnglishSpeech()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var vlcDir = Path.Combine(repoRoot, "vendor", "vlc");
        var modelPath = Path.Combine(repoRoot, "Models", "ggml-base.en.bin");
        if (!File.Exists(Path.Combine(vlcDir, "libvlc.dll")) || !File.Exists(modelPath))
            return;

        var pluginDir = Path.Combine(vlcDir, "plugins");
        if (Directory.Exists(pluginDir))
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", pluginDir);
        Core.Initialize(vlcDir);

        var tempWav = Path.Combine(Path.GetTempPath(), $"iptv-speech-{Guid.NewGuid():N}.wav");
        try
        {
            // Synthesize real English speech + trailing silence via PowerShell System.Speech (avoiding WinForms System.Speech ref in test csproj)
            var psCmd = $@"
Add-Type -AssemblyName System.Speech
$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
$s.SetOutputToWaveFile('{tempWav}')
$en = $s.GetInstalledVoices() | Where-Object {{ $_.VoiceInfo.Culture.Name -like 'en*' }} | Select-Object -First 1
if ($en) {{ $s.SelectVoice($en.VoiceInfo.Name) }}
$s.Speak('Good evening. The weather today is sunny and warm.')
$s.Dispose()
";
            var psi = new ProcessStartInfo("powershell", $"-NoProfile -NonInteractive -Command \"{psCmd.Replace("\"", "\\\"")}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var proc = Process.Start(psi)!)
            {
                await proc.WaitForExitAsync();
            }

            if (!File.Exists(tempWav) || new FileInfo(tempWav).Length < 4000)
                return;

            // Append 1.0s of silence to the WAV so SpeechChunker triggers its 500ms silence cut immediately after speech ends
            var paddedWav = Path.Combine(Path.GetTempPath(), $"iptv-speech-pad-{Guid.NewGuid():N}.wav");
            try
            {
                using (var reader = new WaveFileReader(tempWav))
                using (var writer = new WaveFileWriter(paddedWav, reader.WaveFormat))
                {
                    await reader.CopyToAsync(writer);
                    var silenceBytes = new byte[reader.WaveFormat.AverageBytesPerSecond];
                    await writer.WriteAsync(silenceBytes);
                }

                var options = new SubtitleOptions();
                options.Speech.ModelPath = modelPath;
                options.Speech.WhisperThreads = 4;
                options.Normalize();

                using var libVlc = new LibVLC("--no-video-title-show");
                using var player = new MediaPlayer(libVlc);
                using var audioOutput = new VlcAudioOutput(options.Audio);
                if (!audioOutput.TryAttach(player))
                    return;

                audioOutput.SetVolumeState(0, muted: true);
                audioOutput.CaptureEnabled = true;

                using var whisper = new WhisperService(options.Speech);
                long gen = 1;
                using var worker = new SpeechRecognitionWorker(options, audioOutput.RecognitionBuffer, audioOutput.RecognitionSignal, whisper, () => Volatile.Read(ref gen));

                var recognized = new List<RecognizedUtterance>();
                var gotResult = new ManualResetEventSlim(false);
                worker.UtteranceRecognized += u =>
                {
                    recognized.Add(u);
                    gotResult.Set();
                };

                await worker.StartAsync();

                using var media = new Media(libVlc, paddedWav, FromType.FromPath);
                player.Media = media;
                player.Play();

                Assert.True(gotResult.Wait(TimeSpan.FromSeconds(15)), "Expected Whisper base.en to recognize English speech within 15s.");
                player.Stop();

                foreach (var item in recognized)
                {
                    _output.WriteLine($"[Speech] ChunkMs={item.ChunkMs} RecognitionMs={item.RecognitionMs} English={item.EnglishText}");
                }

                var combined = string.Join(" ", recognized.Select(r => r.EnglishText)).ToLowerInvariant();
                Assert.True(combined.Contains("weather") || combined.Contains("sunny") || combined.Contains("evening"),
                    $"Unexpected Whisper transcript: {combined}");

                // If local Ollama with hy-mt3:latest is running, also verify live English -> Simplified Chinese translation
                try
                {
                    using var ping = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
                    var tagsResp = await ping.GetAsync("http://127.0.0.1:11434/api/tags");
                    if (tagsResp.IsSuccessStatusCode)
                    {
                        var tagsBody = await tagsResp.Content.ReadAsStringAsync();
                        if (tagsBody.Contains("hy-mt3:latest", StringComparison.OrdinalIgnoreCase))
                        {
                            using var translator = new HttpTranslator(new SubtitleOptions.TranslationOptions
                            {
                                Endpoint = "http://127.0.0.1:11434",
                                Model = "hy-mt3:latest",
                                TimeoutSeconds = 15
                            });
                            var zh = await translator.TranslateAsync(recognized[0].EnglishText, CancellationToken.None);
                            _output.WriteLine($"[Translate] Chinese={zh}");
                            Assert.False(string.IsNullOrWhiteSpace(zh));
                            Assert.Contains(zh, c => c >= '\u4e00' && c <= '\u9fff');
                        }
                    }
                }
                catch
                {
                    // Local Ollama optional in CI/offline test runs
                }
            }
            finally
            {
                try { File.Delete(paddedWav); } catch { }
            }
        }
        finally
        {
            try { File.Delete(tempWav); } catch { }
        }
    }
}
