using System.Text.RegularExpressions;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public sealed record ParseResult(List<Channel> Channels, string? EpgUrl, int SkippedLines);

public static partial class M3uParser
{
    private const string NameKey = "\0name";

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9_-]*)=""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex(@"\s*\(\s*\d+\s*p\s*\)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ResolutionRegex();

    public static ParseResult Parse(string content)
    {
        var channels = new List<Channel>();
        Dictionary<string, string>? pending = null;
        var pendingHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? epgUrl = null;
        var skipped = 0;
        var lineNo = 0;

        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } rawLine)
        {
            lineNo++;
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                var match = AttributeRegex().Match(line);
                while (match.Success)
                {
                    if (match.Groups[1].Value.Equals("x-tvg-url", StringComparison.OrdinalIgnoreCase))
                        epgUrl = match.Groups[2].Value;
                    match = match.NextMatch();
                }
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line["#EXTINF:".Length..];
                var comma = FindUnquotedComma(rest);
                var attrPart = comma >= 0 ? rest[..comma] : rest;
                var rawName = comma >= 0 ? rest[(comma + 1)..].Trim() : string.Empty;

                pending = ParseAttributes(attrPart);
                pending[NameKey] = ResolutionRegex().Replace(rawName, string.Empty).Trim();
                pending["\0rawName"] = rawName;

                pendingHeaders.Clear();
                if (pending.TryGetValue("http-user-agent", out var ua))
                    pendingHeaders["User-Agent"] = ua;
                if (pending.TryGetValue("http-referrer", out var referer) ||
                    pending.TryGetValue("http-referer", out referer))
                    pendingHeaders["Referer"] = referer;
                continue;
            }

            if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
            {
                var option = line["#EXTVLCOPT:".Length..];
                var eq = option.IndexOf('=');
                if (eq > 0)
                {
                    var key = option[..eq].Trim();
                    var value = option[(eq + 1)..].Trim();
                    if (key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase))
                        pendingHeaders["User-Agent"] = value;
                    else if (key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase) ||
                             key.Equals("http-referer", StringComparison.OrdinalIgnoreCase))
                        pendingHeaders["Referer"] = value;
                }
                continue;
            }

            if (line.StartsWith('#'))
                continue;

            if (pending is not null && IsUrl(line))
            {
                channels.Add(BuildChannel(pending, pendingHeaders, line, lineNo));
                pending = null;
                pendingHeaders.Clear();
            }
            else
            {
                skipped++;
            }
        }

        return new ParseResult(channels, epgUrl, skipped);
    }

    private static Channel BuildChannel(
        Dictionary<string, string> attrs,
        IReadOnlyDictionary<string, string> headers,
        string url,
        int lineNo)
    {
        var rawName = attrs.GetValueOrDefault("\0rawName", string.Empty);
        var name = attrs.GetValueOrDefault(NameKey, rawName);
        var id = attrs.GetValueOrDefault("tvg-id", string.Empty);
        var (code, country, language) = CountryLanguageMapper.Map(attrs, name);

        var categories = attrs.GetValueOrDefault("group-title", string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrWhiteSpace(name))
            name = string.IsNullOrWhiteSpace(id) ? url : id;

        return new Channel
        {
            Id = id,
            Name = name,
            RawName = rawName,
            Logo = NullIfEmpty(attrs.GetValueOrDefault("tvg-logo")),
            CountryCode = code,
            Country = country,
            Language = language,
            Categories = categories,
            Url = url,
            Headers = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase),
            SourceLine = lineNo
        };
    }

    private static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var match = AttributeRegex().Match(text);
        while (match.Success)
        {
            result[match.Groups[1].Value] = match.Groups[2].Value.Replace("&quot;", "\"");
            match = match.NextMatch();
        }
        return result;
    }

    private static int FindUnquotedComma(string text)
    {
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
                inQuotes = !inQuotes;
            else if (text[i] == ',' && !inQuotes)
                return i;
        }
        return -1;
    }

    private static bool IsUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" or "udp" or "rtmp" or "rtmps";

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
