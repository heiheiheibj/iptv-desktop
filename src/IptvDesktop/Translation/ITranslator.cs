namespace IptvDesktop.Translation;

public interface ITranslator
{
    event Action<string>? TranslationFailed
    {
        add { }
        remove { }
    }

    Task<string> TranslateAsync(
        string englishText,
        CancellationToken cancellationToken);

    Task<string> TranslateAsync(
        string sourceText,
        bool isPartial,
        Action<string>? onStreamDelta,
        CancellationToken cancellationToken) =>
        TranslateAsync(sourceText, cancellationToken);
}
