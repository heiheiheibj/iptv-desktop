using System.Diagnostics;
using IptvDesktop.LiveCaption.Audio;
using IptvDesktop.LiveCaption.Recognition;
using IptvDesktop.LiveCaption.Translation;
using NAudio.Wave;

namespace LiveCaptionE2EProbe;

/// <summary>
/// Minimal end-to-end pipeline probe, no UI involved:
///   WAV file (TTS-generated English) -> whisper.cpp ASR -> Ollama translation.
/// Uses the exact production classes (WhisperService / PromptBuilder / OllamaClient).
/// Usage: LiveCaptionE2EProbe [wavPath] [language]   (defaults: e2e_en.wav, en)
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string root = FindRoot();
        string wavPath = args.Length > 0 ? args[0] : Path.Combine(root, "tools", "LiveCaptionE2EProbe", "e2e_en.wav");
        string language = args.Length > 1 ? args[1] : "en";

        if (!File.Exists(wavPath))
        {
            await Console.Error.WriteLineAsync($"input audio not found: {wavPath}");
            return 2;
        }

        // ---- Stage 1: ASR ----
        string nativeDir = Path.Combine(root, "Native", "whisper", "build", "bin", "Release");
        string modelPath = Path.Combine(root, "Models", "whisper", "ggml-large-v3-turbo-q5_0.bin");
        Console.WriteLine($"[1] ASR: model={Path.GetFileName(modelPath)} audio={Path.GetFileName(wavPath)} lang={language}");

        string recognized;
        try
        {
            using var service = new WhisperProcessService(new WhisperOptions
            {
                ModelPath = modelPath,
                NativeDirectory = nativeDir,
                Threads = Math.Max(1, Environment.ProcessorCount / 2),
                Language = language,
            });
            var loadSw = Stopwatch.StartNew();
            service.LoadModel();
            loadSw.Stop();
            Console.WriteLine($"    model loaded in {loadSw.ElapsedMilliseconds} ms");

            float[] audio = ReadAudio16k(wavPath);
            Console.WriteLine($"    audio: {audio.Length / 16000.0:F1} s @16kHz mono");
            var sw = Stopwatch.StartNew();
            var result = await service.RecognizeAsync(audio, language, CancellationToken.None);
            sw.Stop();
            recognized = result.Text.Trim();
            Console.WriteLine($"    recognized ({result.Language}, {sw.ElapsedMilliseconds} ms): {recognized}");
            if (string.IsNullOrWhiteSpace(recognized))
            {
                await Console.Error.WriteLineAsync("[FAIL] ASR produced no text");
                return 3;
            }
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[FAIL] ASR stage: {ex.Message}");
            return 3;
        }

        // ---- Stage 2: Ollama translation (production OllamaClient) ----
        Console.WriteLine("[2] Translation via Ollama (production OllamaClient)");
        try
        {
            var options = new TranslationOptions();
            using var client = new OllamaClient(options.OllamaUrl, options.OllamaModel, options);
            await client.EnsureHealthyAsync();
            string prompt = PromptBuilder.Build(recognized, options.TargetLanguage);
            var sw = Stopwatch.StartNew();
            string translated = await client.GenerateAsync(prompt, CancellationToken.None);
            sw.Stop();
            Console.WriteLine($"    translated ({sw.ElapsedMilliseconds} ms): {translated.Trim()}");
            if (string.IsNullOrWhiteSpace(translated))
            {
                await Console.Error.WriteLineAsync("[FAIL] translation produced no text");
                return 4;
            }
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[FAIL] Translation stage: {ex.Message}");
            return 4;
        }

        Console.WriteLine("[OK] End-to-end pipeline passed (ASR + Ollama translation)");
        return 0;
    }

    private static float[] ReadAudio16k(string path)
    {
        using var reader = new AudioFileReader(path);
        var all = new List<float>();
        var buffer = new float[reader.WaveFormat.SampleRate];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            all.AddRange(buffer.AsSpan(0, read).ToArray());
        if (reader.WaveFormat.Channels != 1)
            throw new InvalidOperationException($"audio must be mono, got {reader.WaveFormat}");
        float[] samples = all.ToArray();
        return reader.WaveFormat.SampleRate == 16000
            ? samples
            : AudioResampler.ResampleMono(samples, reader.WaveFormat.SampleRate, 16000);
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "iptv.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
