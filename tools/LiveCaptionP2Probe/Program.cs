using System.Diagnostics;
using System.Text.Json;
using IptvDesktop.LiveCaption.Recognition;
using NAudio.Wave;

namespace LiveCaptionP2Probe;

internal static class Program
{
    private static async Task<int> Main()
    {
        string root = FindRoot();
        string native = Path.Combine(root, "Native", "whisper", "build", "bin", "Release");
        string model = Path.Combine(root, "Models", "whisper", "ggml-large-v3-turbo-q5_0.bin");
        string evidence = Path.Combine(root, "docs", "LiveCaption", "evidence", "P2");
        Directory.CreateDirectory(evidence);
        var report = new List<object>();

        try
        {
            using var service = new WhisperService(new WhisperOptions
            {
                ModelPath = model,
                NativeDirectory = native,
                Threads = Math.Max(1, Environment.ProcessorCount),
                Language = "auto",
            });
            var loadSw = Stopwatch.StartNew();
            service.LoadModel();
            loadSw.Stop();

            var samples = new (string Language, string File)[]
            {
                ("en", Path.Combine(root, "Native", "whisper", "src", "samples", "jfk.wav")),
                ("ja", Path.Combine(evidence, "..", "P0", "audio", "sample_ja.mp3")),
                ("ko", Path.Combine(evidence, "..", "P0", "audio", "sample_ko.mp3")),
            };

            foreach (var (language, file) in samples)
            {
                float[] audio = ReadAudio(file);
                var sw = Stopwatch.StartNew();
                var result = await service.RecognizeAsync(audio, language, CancellationToken.None);
                sw.Stop();
                report.Add(new
                {
                    Language = language,
                    Detected = result.Language,
                    result.Text,
                    InferenceMs = result.ElapsedMilliseconds,
                    TotalMs = sw.ElapsedMilliseconds,
                    Samples = audio.Length,
                });
                Console.WriteLine($"[{language}] {result.Language}: {result.Text}");
            }
            report.Insert(0, new { ModelLoadMs = loadSw.ElapsedMilliseconds });
        }
        catch (Exception ex)
        {
            report.Add(new { Error = ex.ToString() });
            await Console.Error.WriteLineAsync(ex.ToString());
        }

        string path = Path.Combine(evidence, "whisper_pinvoke.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"报告：{path}");
        return 0;
    }

    private static float[] ReadAudio(string path)
    {
        using var reader = new AudioFileReader(path);
        var all = new List<float>();
        var buffer = new float[reader.WaveFormat.SampleRate];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            all.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        if (reader.WaveFormat.Channels != 1)
            throw new InvalidOperationException($"测试音频必须为 mono，实际 {reader.WaveFormat}");
        float[] samples = all.ToArray();
        return reader.WaveFormat.SampleRate == 16000
            ? samples
            : IptvDesktop.LiveCaption.Audio.AudioResampler.ResampleMono(samples, reader.WaveFormat.SampleRate, 16000);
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
