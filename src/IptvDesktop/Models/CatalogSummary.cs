namespace IptvDesktop.Models;

public sealed class CatalogSummary
{
    public string SourceUrl { get; set; } = string.Empty;
    public string LoadedAtUtc { get; set; } = string.Empty;
    public int Total { get; set; }
    public string? EpgUrl { get; set; }
    public Dictionary<string, int> ByCountry { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ByCategory { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ByLanguage { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string ToReadableText()
    {
        var lines = new List<string>
        {
            "IPTV 频道分类统计",
            $"片源：{SourceUrl}",
            $"生成时间（UTC）：{LoadedAtUtc}",
            $"频道总数：{Total}",
            $"EPG：{EpgUrl ?? "未提供"}",
            string.Empty,
            "按国家/地区："
        };
        lines.AddRange(ByCountry.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"  {p.Key,-20} {p.Value,6}"));
        lines.Add(string.Empty);
        lines.Add("按分类：");
        lines.AddRange(ByCategory.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"  {p.Key,-24} {p.Value,6}"));
        lines.Add(string.Empty);
        lines.Add("按语言：");
        lines.AddRange(ByLanguage.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"  {p.Key,-20} {p.Value,6}"));
        return string.Join(Environment.NewLine, lines);
    }
}
