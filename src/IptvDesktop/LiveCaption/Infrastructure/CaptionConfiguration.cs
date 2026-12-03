using System.Text.Json;
using IptvDesktop.LiveCaption.Audio;
using IptvDesktop.LiveCaption.Recognition;
using IptvDesktop.LiveCaption.Translation;

namespace IptvDesktop.LiveCaption.Infrastructure;

public sealed class CaptionConfiguration
{
    public AudioCaptureMode CaptureMode { get; set; } = AudioCaptureMode.Auto;
    public WhisperOptions Recognition { get; set; } = new();
    public TranslationOptions Translation { get; set; } = new();
    public int SubtitleDisplayMilliseconds { get; set; } = 5000;
    public int SubtitleDelayMilliseconds { get; set; }
    public int SubtitleFontSize { get; set; } = 28;
    public bool ShowOriginal { get; set; }

    public static CaptionConfiguration Load(string path)
    {
        if (!File.Exists(path)) return new CaptionConfiguration();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var cfg = new CaptionConfiguration();
        var root = doc.RootElement;

        if (root.TryGetProperty("AudioCapture", out var audio) &&
            audio.TryGetProperty("Mode", out var mode) &&
            Enum.TryParse<AudioCaptureMode>(mode.GetString(), ignoreCase: true, out var parsed))
            cfg.CaptureMode = parsed;

        if (root.TryGetProperty("Recognition", out var rec))
        {
            cfg.Recognition.ModelPath = GetString(rec, "Model", cfg.Recognition.ModelPath);
            cfg.Recognition.Language = GetString(rec, "LanguageMode", cfg.Recognition.Language ?? "");
            if (rec.TryGetProperty("WindowSeconds", out var w)) cfg.Recognition.WindowSeconds = w.GetInt32();
            if (rec.TryGetProperty("StepSeconds", out var s)) cfg.Recognition.StepSeconds = s.GetInt32();
            if (rec.TryGetProperty("Threads", out var t) && t.GetInt32() > 0) cfg.Recognition.Threads = t.GetInt32();
            if (rec.TryGetProperty("UseGpu", out var g)) cfg.Recognition.UseGpu = g.GetBoolean();
        }

        if (root.TryGetProperty("Translation", out var tr))
        {
            cfg.Translation.ModelPath = GetString(tr, "Model", cfg.Translation.ModelPath);
            cfg.Translation.TargetLanguage = GetString(tr, "TargetLanguage", cfg.Translation.TargetLanguage);
            cfg.Translation.PreferGpu = !tr.TryGetProperty("PreferGpu", out var preferGpu) || preferGpu.GetBoolean();
            if (tr.TryGetProperty("MaxTokens", out var m)) cfg.Translation.MaxTokens = m.GetInt32();
            if (tr.TryGetProperty("Temperature", out var temp)) cfg.Translation.Temperature = temp.GetDouble();
            if (tr.TryGetProperty("TopP", out var p)) cfg.Translation.TopP = p.GetDouble();
            if (tr.TryGetProperty("TopK", out var k)) cfg.Translation.TopK = k.GetInt32();
            if (tr.TryGetProperty("RepeatPenalty", out var rp)) cfg.Translation.RepeatPenalty = rp.GetDouble();
        }

        if (root.TryGetProperty("Subtitle", out var sub))
        {
            if (sub.TryGetProperty("DelayMilliseconds", out var delay)) cfg.SubtitleDelayMilliseconds = delay.GetInt32();
            if (sub.TryGetProperty("FontSize", out var size)) cfg.SubtitleFontSize = size.GetInt32();
            if (sub.TryGetProperty("Mode", out var modeValue))
                cfg.ShowOriginal = string.Equals(modeValue.GetString(), "Bilingual", StringComparison.OrdinalIgnoreCase);
        }

        return cfg;
    }

    private static string GetString(JsonElement parent, string name, string fallback) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
}
