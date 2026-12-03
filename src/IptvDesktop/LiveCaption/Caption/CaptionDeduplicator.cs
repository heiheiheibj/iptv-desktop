namespace IptvDesktop.LiveCaption.Caption;

/// <summary>
/// Emits only newly stabilised text from overlapping recognition windows.
/// Uses prefix/overlap alignment because word-level timestamps are not available in V1.
/// </summary>
public sealed class CaptionDeduplicator
{
    private const int MaxOverlapCharacters = 80;
    private string _lastEmitted = "";

    public string Append(string newText)
    {
        string text = (newText ?? "").Trim();
        if (text.Length == 0) return "";
        if (_lastEmitted.Length == 0)
        {
            _lastEmitted = text;
            return text;
        }
        if (text.StartsWith(_lastEmitted, StringComparison.Ordinal))
        {
            string suffix = text[_lastEmitted.Length..].Trim();
            _lastEmitted = text;
            return suffix;
        }
        if (_lastEmitted.StartsWith(text, StringComparison.Ordinal)) return "";

        int limit = Math.Min(MaxOverlapCharacters, Math.Min(_lastEmitted.Length, text.Length));
        for (int n = limit; n > 0; n--)
        {
            if (_lastEmitted.EndsWith(text[..n], StringComparison.Ordinal))
            {
                string suffix = text[n..].Trim();
                _lastEmitted = text;
                return suffix;
            }
        }
        _lastEmitted = text;
        return text;
    }

    public void Reset() => _lastEmitted = "";
}
