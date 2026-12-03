namespace IptvDesktop.LiveCaption.Caption;

public sealed class CaptionSegment
{
    public long GenerationId { get; set; }
    public long StartTimestamp { get; set; }
    public long EndTimestamp { get; set; }
    public string SourceLanguage { get; set; } = "";
    public string SourceText { get; set; } = "";
    public string TranslatedText { get; set; } = "";
    public bool IsFinal { get; set; }
}
