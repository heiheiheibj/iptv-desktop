using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Speech;
using IptvDesktop.Translation;
using LibVLCSharp.Shared;
using Xunit.Abstractions;

namespace IptvDesktop.Tests.Subtitle;

public class SpeechPipelineTests
{
    private readonly ITestOutputHelper _output;

    public SpeechPipelineTests(ITestOutputHelper output) => _output = output;

    [IntegrationFact("ggml-base.en.bin", audio: true)]
    [Trait("Category", "Integration")]
    public async Task EndToEnd_LibVlcAudio_To_WhisperBaseEn_RecognizesEnglishSpeech()
    {
        var vlcDir = IntegrationFactAttribute.Vlc;
        var modelPath = Path.Combine(IntegrationFactAttribute.Root, "Models", "ggml-base.en.bin");
        var pluginDir = Path.Combine(vlcDir, "plugins");
        if (Directory.Exists(pluginDir))
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", pluginDir);
        Core.Initialize(vlcDir);

        // Windows SAPI 合成 “Good evening. The weather today is sunny and warm.” 后补 1 秒静音触发分句。
        // 固定样本让测试不依赖本机语音包、PowerShell 或系统临时目录。
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech-en.flac");
        Assert.True(File.Exists(fixture), $"Missing speech fixture: {fixture}");
        var options = new SubtitleOptions();
        options.Speech.ModelPath = modelPath;
        options.Speech.WhisperThreads = 4;
        options.Normalize();

        using var libVlc = new LibVLC("--no-video-title-show");
        using var player = new MediaPlayer(libVlc);
        using var audioOutput = new VlcAudioOutput(options.Audio);
        Assert.True(audioOutput.TryAttach(player), "VLC 音频捕获初始化失败");
        audioOutput.SetVolumeState(0, muted: true);
        audioOutput.CaptureEnabled = true;

        using var whisper = new WhisperService(options.Speech);
        long gen = 1;
        using var worker = new SpeechRecognitionWorker(options, audioOutput.RecognitionBuffer, audioOutput.RecognitionSignal, whisper, () => Volatile.Read(ref gen));

        var recognized = new TaskCompletionSource<RecognizedUtterance>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.UtteranceRecognized += item => recognized.TrySetResult(item);
        await worker.StartAsync();

        using var media = new Media(libVlc, fixture, FromType.FromPath);
        player.Media = media;
        Assert.True(player.Play());
        var item = await recognized.Task.WaitAsync(TimeSpan.FromSeconds(15));
        player.Stop();
        _output.WriteLine($"[Speech] ChunkMs={item.ChunkMs} RecognitionMs={item.RecognitionMs} English={item.EnglishText}");
        var text = item.EnglishText.ToLowerInvariant();
        Assert.True(text.Contains("weather") || text.Contains("sunny") || text.Contains("evening"),
            $"Unexpected Whisper transcript: {text}");
    }

    [IntegrationFact(ollama: true)]
    [Trait("Category", "Integration")]
    public async Task Ollama_TranslatesSpeechSampleToChinese()
    {
        using var translator = new HttpTranslator(new SubtitleOptions.TranslationOptions
        {
            Endpoint = "http://127.0.0.1:11434",
            Model = "hy-mt3:latest",
            TimeoutSeconds = 15
        });
        var zh = await translator.TranslateAsync("Good evening. The weather today is sunny and warm.", CancellationToken.None);
        _output.WriteLine($"[Translate] Chinese={zh}");
        Assert.False(string.IsNullOrWhiteSpace(zh));
        Assert.Contains(zh, c => c >= '\u4e00' && c <= '\u9fff');
    }
}
