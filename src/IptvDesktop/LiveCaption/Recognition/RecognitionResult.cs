namespace IptvDesktop.LiveCaption.Recognition;

public sealed class RecognitionResult
{
    public string Language { get; set; } = "";
    public string Text { get; set; } = "";
    public long StartTimestamp { get; set; }
    public long EndTimestamp { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public bool IsFinal { get; set; }
}
