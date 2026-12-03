namespace IptvDesktop.LiveCaption.Translation;

public sealed class TranslationOptions
{
    public string ServerExecutable { get; set; } = "";
    public string CpuExecutable { get; set; } = "";
    public string CudaExecutable { get; set; } = "";
    public bool PreferGpu { get; set; } = true;
    public string ModelPath { get; set; } = "";
    public string TargetLanguage { get; set; } = "简体中文";
    public int ContextSize { get; set; } = 2048;
    public int Threads { get; set; }
    public int GpuLayers { get; set; }
    public int MaxTokens { get; set; } = 256;
    public double Temperature { get; set; } = 0.7;
    public double TopP { get; set; } = 0.6;
    public int TopK { get; set; } = 20;
    public double RepeatPenalty { get; set; } = 1.05;
    public int QueueCapacity { get; set; } = 16;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public int MaxAgeMilliseconds { get; set; } = 10000;
}
