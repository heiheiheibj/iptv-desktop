using NAudio.CoreAudioApi;

namespace IptvDesktop.Tests.Subtitle;

/// <summary>xUnit 2 在发现时读取 Fact.Skip。只跳过缺少运行条件的用例，实际执行中的错误仍然失败。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IntegrationFactAttribute : FactAttribute
{
    internal static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    internal static readonly string Vlc = Path.Combine(Root, "vendor", "vlc");

    public IntegrationFactAttribute(string? model = null, bool audio = false, bool ollama = false, bool recording = false)
    {
        if (model is not null && !File.Exists(Path.Combine(Root, "Models", model)))
            Skip = $"缺少语音模型 Models/{model}";
        else if (model is not null && !File.Exists(Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "whisper.dll")))
            Skip = "缺少 Whisper win-x64 原生运行库";
        else if (audio || recording)
            Skip = MissingVlcRequirement(audio);
        if (Skip is null && recording && IptvDesktop.Services.RecordingService.FindFfmpegExecutable() is null)
            Skip = "缺少生成本地录像样本所需的 FFmpeg";
        if (Skip is null && ollama)
            Skip = MissingTranslationRequirement();
    }

    private static string? MissingVlcRequirement(bool audio)
    {
        foreach (var name in new[] { "libvlc.dll", "libvlccore.dll", @"plugins\audio_output\libamem_plugin.dll" })
            if (!File.Exists(Path.Combine(Vlc, name)))
                return $"缺少 VLC 运行库文件 {name}";
        if (!audio) return null;
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return device.State == DeviceState.Active ? null : "没有可用的默认音频输出设备";
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            return $"无法访问 WASAPI 默认音频输出设备（{ex.ErrorCode:X8}）";
        }
    }

    private static string? MissingTranslationRequirement()
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(1.5) };
        try
        {
            var tags = http.GetStringAsync("http://127.0.0.1:11434/api/tags").GetAwaiter().GetResult();
            return tags.Contains("hy-mt3:latest", StringComparison.OrdinalIgnoreCase)
                ? null : "Ollama 未安装 hy-mt3:latest";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return "本机 Ollama 服务不可用（127.0.0.1:11434）";
        }
    }
}
