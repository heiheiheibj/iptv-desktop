namespace IptvDesktop.Translation;

public interface ITranslator
{
    Task<string> TranslateAsync(
        string englishText,
        CancellationToken cancellationToken);
}
