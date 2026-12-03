namespace IptvDesktop.LiveCaption.Translation;

public sealed class TranslationResult
{
    public string Text { get; set; } = "";
    public long ElapsedMilliseconds { get; set; }
    public bool Expired { get; set; }
    public string? Error { get; set; }

    public static TranslationResult Fail(string error, bool expired = false) =>
        new() { Error = error, Expired = expired };
}
