namespace IptvDesktop.LiveCaption.Translation;

public sealed class TranslationOptions
{
    public string OllamaUrl { get; set; } = "http://127.0.0.1:11434";
    public string OllamaModel { get; set; } = "hy-mt3";
    public string TargetLanguage { get; set; } = "简体中文";
    public int MaxTokens { get; set; } = 256;
    public double Temperature { get; set; } = 0.7;
    public double TopP { get; set; } = 0.6;
    public int TopK { get; set; } = 20;
    public double RepeatPenalty { get; set; } = 1.05;
    public int QueueCapacity { get; set; } = 16;
    public int RequestTimeoutSeconds { get; set; } = 30;
    // 识别一个窗口本身要 10~15 秒，翻译排队还要几秒；10 秒会让每个片段在入队时就过期，
    // 字幕永远出不来。放宽到 60 秒（切台/关闭仍由 generation + CTS 即时失效）。
    public int MaxAgeMilliseconds { get; set; } = 60000;
}
