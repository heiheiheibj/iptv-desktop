namespace IptvDesktop.LiveCaption.Translation;

public sealed class TranslationRequest
{
    public TranslationRequest(string text, string sourceLanguage, long generationId, DateTimeOffset expiresAt)
    {
        Text = text;
        SourceLanguage = sourceLanguage;
        GenerationId = generationId;
        ExpiresAt = expiresAt;
    }

    public string Text { get; }
    public string SourceLanguage { get; }
    public long GenerationId { get; }
    public DateTimeOffset ExpiresAt { get; }
    public TaskCompletionSource<TranslationResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
