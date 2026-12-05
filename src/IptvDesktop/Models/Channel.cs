using System.Text.Json.Serialization;

namespace IptvDesktop.Models;

public sealed class Channel
{
    private string _id = string.Empty;
    private string _url = string.Empty;
    private string _countryCode = string.Empty;
    private string _country = "其他";
    private List<string> _categories = new();
    private string? _cachedKey;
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

    /// <summary>缓存/收藏/测活使用的稳定键：tvg-id 为空时回退 URL，避免无 ID 频道共用一个键。</summary>
    [JsonIgnore]
    public string Key => _cachedKey ??= string.IsNullOrWhiteSpace(_id) ? "url:" + _url.Trim() : _id.Trim();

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
            _cachedKey = null;
        }
    }

    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
}
