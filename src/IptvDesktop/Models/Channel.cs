using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace IptvDesktop.Models;

public sealed class Channel
{
    private string _id = string.Empty;
    private string _url = string.Empty;
    private string _countryCode = string.Empty;
    private string _country = "其他";
    private List<string> _categories = new();
    private string? _cachedKey;
    private string? _urlOnlyLineKey;
    private string? _cachedCategoryText;
    private string? _cachedCountryDisplay;
    private string[]? _cachedTranslatedCategories;
    private int _cachedCountryRank = -1;

    public string Id
    {
        get => _id;
        set
        {
            _id = value ?? string.Empty;
            _cachedKey = null;
        }
    }

    /// <summary>节目单及旧记录迁移使用的频道键：tvg-id 为空时回退 URL，避免无 ID 频道共用一个键。</summary>
    [JsonIgnore]
    public string Key => _cachedKey ??= string.IsNullOrWhiteSpace(_id) ? "url:" + _url.Trim() : _id.Trim();

    /// <summary>
    /// 内部线路键。测活、收藏、最近播放和自动切源都按地址及请求头区分线路，
    /// 避免同一 tvg-id 的多个备用源互相覆盖。该值不用于 EPG 的 m3u_key。
    /// </summary>
    [JsonIgnore]
    public string LineKey => Headers is { Count: > 0 }
        ? BuildLineKey(_url, Headers)
        : _urlOnlyLineKey ??= BuildLineKey(_url, null);

    internal static bool IsLineKey(string key) =>
        key.Length == 69 && key.StartsWith("line:", StringComparison.OrdinalIgnoreCase)
        && !key.AsSpan(5).ContainsAnyExcept("0123456789abcdefABCDEF");

    /// <summary>旧版持久化记录可能使用的键，用于载入目录后的兼容迁移。</summary>
    [JsonIgnore]
    public IEnumerable<string> LegacyKeys
    {
        get
        {
            yield return Key;
            if (!string.IsNullOrWhiteSpace(_url))
                yield return "url:" + _url.Trim();
        }
    }

    public string Name { get; set; } = string.Empty;
    public string RawName { get; set; } = string.Empty;
    public string? Logo { get; set; }

    public string CountryCode
    {
        get => _countryCode;
        set
        {
            _countryCode = value;
            _cachedCountryDisplay = null;
            _cachedCountryRank = -1;
        }
    }

    public string Country
    {
        get => _country;
        set
        {
            _country = value;
            _cachedCountryDisplay = null;
            _cachedCountryRank = -1;
        }
    }

    public string Language { get; set; } = "其他";

    public List<string> Categories
    {
        get => _categories;
        set
        {
            _categories = value ?? new List<string>();
            _cachedCategoryText = null;
            _cachedTranslatedCategories = null;
        }
    }

    public string Url
    {
        get => _url;
        set
        {
            _url = value ?? string.Empty;
            _urlOnlyLineKey = null;
            _cachedKey = null;
        }
    }

    private Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Headers
    {
        get => _headers;
        set
        {
            // JSON 反序列化默认使用区分大小写的字典。播放、录像和测活必须读取同一组头。
            if (value?.Comparer == StringComparer.OrdinalIgnoreCase)
            {
                _headers = value;
                return;
            }
            _headers = new(StringComparer.OrdinalIgnoreCase);
            if (value is not null)
                foreach (var pair in value)
                    _headers[pair.Key] = pair.Value;
        }
    }
    public int SourceLine { get; set; }
    public bool IsCustomImported { get; set; }
    public string SearchBlob { get; set; } = string.Empty;

    [JsonIgnore]
    public string[] TranslatedCategories => _cachedTranslatedCategories ??=
        _categories.Count == 0
            ? new[] { "未分类" }
            : _categories.Select(CategoryTranslator.Translate).ToArray();

    [JsonIgnore]
    public string CategoryText => _cachedCategoryText ??=
        _categories.Count == 0 ? "未分类" : string.Join(" / ", TranslatedCategories);

    [JsonIgnore]
    public string CountryDisplay => _cachedCountryDisplay ??=
        string.IsNullOrEmpty(_countryCode) ? _country : $"{_country} ({_countryCode.ToUpperInvariant()})";

    /// <summary>国家优先级缓存：中国大陆(0) → 香港(1) → 台湾(2) → 澳门(3) → 其它(4)。</summary>
    [JsonIgnore]
    public int CountryRank => _cachedCountryRank >= 0
        ? _cachedCountryRank
        : (_cachedCountryRank = ComputeCountryRank());

    private int ComputeCountryRank()
    {
        var country = _country ?? string.Empty;
        var code = (_countryCode ?? string.Empty).AsSpan().Trim();
        if (country.Contains("中国大陆") ||
            code.Equals("CN", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("CHN", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (country.Contains("香港") ||
            code.Equals("HK", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("HKG", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (country.Contains("台湾") ||
            code.Equals("TW", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("TWN", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (country.Contains("澳门") ||
            code.Equals("MO", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("MAC", StringComparison.OrdinalIgnoreCase))
            return 3;
        return 4;
    }

    internal static string BuildLineKey(string? url, IReadOnlyDictionary<string, string>? headers)
    {
        var builder = new StringBuilder((url?.Length ?? 0) + 64);
        builder.Append((url ?? string.Empty).Trim());
        if (headers is not null)
        {
            foreach (var pair in headers
                         .Where(p => !string.IsNullOrWhiteSpace(p.Key))
                         .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append('\n')
                    .Append(pair.Key.Trim().ToLowerInvariant())
                    .Append('=')
                    .Append(pair.Value?.Trim());
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return "line:" + Convert.ToHexString(hash).ToLowerInvariant();
    }
}
