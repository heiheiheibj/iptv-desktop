using System.Text.Json.Serialization;

namespace IptvDesktop.Models;

public sealed class Channel
{
    private string _countryCode = string.Empty;
    private string _country = "其他";
    private List<string> _categories = new();
    private string? _cachedCategoryText;
    private string? _cachedCountryDisplay;
    private string[]? _cachedTranslatedCategories;

    public string Id { get; set; } = string.Empty;

    /// <summary>缓存/收藏/测活使用的稳定键：tvg-id 为空时回退 URL，避免无 ID 频道共用一个键。</summary>
    [JsonIgnore]
    public string Key => string.IsNullOrWhiteSpace(Id) ? "url:" + Url.Trim() : Id.Trim();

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
        }
    }

    public string Country
    {
        get => _country;
        set
        {
            _country = value;
            _cachedCountryDisplay = null;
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

    public string Url { get; set; } = string.Empty;
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int SourceLine { get; set; }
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
}
