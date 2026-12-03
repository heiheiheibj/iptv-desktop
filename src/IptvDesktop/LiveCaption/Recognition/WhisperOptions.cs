namespace IptvDesktop.LiveCaption.Recognition;

public sealed class WhisperOptions
{
    public string ModelPath { get; set; } = "";
    public string NativeDirectory { get; set; } = "";
    public string? Language { get; set; }
    public int Threads { get; set; }
    public bool UseGpu { get; set; }
    public int WindowSeconds { get; set; } = 6;
    public int StepSeconds { get; set; } = 2;
}
