using System.Text;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>
/// 播放列表与分类统计导出辅助（纯格式化与文件写入，无 WinForms 依赖）。
/// </summary>
public static class PlaylistExportService
{
    public static IReadOnlyList<string> BuildM3uLines(IEnumerable<Channel> channels)
    {
        static string Attr(string? value) => (value ?? string.Empty).Replace("\"", "&quot;");

        var lines = new List<string> { "#EXTM3U" };
        foreach (var channel in channels)
        {
            var name = string.IsNullOrWhiteSpace(channel.RawName) ? channel.Name : channel.RawName;
            var ua = channel.Headers.FirstOrDefault(h => h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).Value;
            var referer = channel.Headers.FirstOrDefault(h => h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)).Value;
            lines.Add($"#EXTINF:-1 tvg-id=\"{Attr(channel.Id)}\" tvg-logo=\"{Attr(channel.Logo)}\" " +
                      $"tvg-country=\"{Attr(channel.CountryCode)}\" tvg-language=\"{Attr(channel.Language)}\" " +
                      $"group-title=\"{Attr(string.Join(';', channel.Categories))}\"" +
                      (string.IsNullOrWhiteSpace(ua) ? string.Empty : $" http-user-agent=\"{Attr(ua)}\"") +
                      (string.IsNullOrWhiteSpace(referer) ? string.Empty : $" http-referrer=\"{Attr(referer)}\"") +
                      $",{name}");
            lines.Add(channel.Url);
        }
        return lines;
    }

    public static void WriteM3u(string filePath, IEnumerable<Channel> channels) =>
        File.WriteAllLines(filePath, BuildM3uLines(channels), new UTF8Encoding(false));

    public static string BuildSummaryWithHistory(string baseSummary, IReadOnlyList<CatalogService.CatalogChange> history)
    {
        if (history.Count == 0)
            return baseSummary;

        var lines = history
            .OrderByDescending(h => h.AtUtc)
            .Select(h => $"{h.AtUtc.LocalDateTime:yyyy-MM-dd HH:mm}  新增 {h.Added}  移除 {h.Removed}  现有 {h.Total}");
        return baseSummary
            + Environment.NewLine + Environment.NewLine
            + "【片源变更历史（最近 60 次）】"
            + Environment.NewLine + string.Join(Environment.NewLine, lines);
    }
}
