using IptvDesktop.Controls;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>
/// 频道列表的筛选/排序纯函数集合（自 MainForm 迁出，可单测）。
/// 输入：频道集合 + 测活结果 + 筛选条件 + 排序模式；无 UI 依赖。
/// </summary>
public static class ChannelListFilter
{
    /// <summary>列表显示上限：虚拟列表可支撑上万行，5000 只是排序成本与低端机体验的保守折中。</summary>
    public const int MaxVisibleRows = 5000;

    public static List<Channel> FilterAndSort(
        IReadOnlyList<Channel> source,
        IReadOnlyDictionary<string, CheckResult> results,
        FilterCriteria criteria,
        string? sortColumn,
        bool sortAscending,
        CancellationToken token)
    {
        var list = new List<Channel>(Math.Min(source.Count, 1024));
        var hasQuery = !string.IsNullOrWhiteSpace(criteria.Query);
        // 有搜索词、收藏夹视图或只看自定义导入源时跨地区全局筛选，但仍受分类与语言约束。
        var hasCountry = !criteria.IgnoreCountries && !criteria.OnlyCustomImported && !hasQuery && criteria.Countries.Count > 0;
        var hasCategory = criteria.Categories.Count > 0;
        var hasLanguage = criteria.Languages.Count > 0;
        var hasLatency = criteria.LatencyMin is not null || criteria.LatencyMax is not null;

        for (var i = 0; i < source.Count; i++)
        {
            if ((i & 511) == 0)
                token.ThrowIfCancellationRequested();

            var c = source[i];
            if (criteria.OnlyCustomImported && !c.IsCustomImported)
                continue;
            if (hasCountry && !criteria.Countries.Contains(c.Country))
                continue;

            if (hasCategory)
            {
                var matchedCat = false;
                foreach (var cat in c.TranslatedCategories)
                {
                    if (criteria.Categories.Contains(cat))
                    {
                        matchedCat = true;
                        break;
                    }
                }
                if (!matchedCat)
                    continue;
            }

            if (hasLanguage && !criteria.Languages.Contains(c.Language))
                continue;

            results.TryGetValue(c.Key, out var res);

            if (criteria.OnlyOnline && res is not { IsOnline: true })
                continue;

            switch (criteria.StatusFilter)
            {
                case "未检测":
                    if (res is not null && res.Status != CheckStatus.Unknown)
                        continue;
                    break;
                case "在线":
                    if (res is not { IsOnline: true })
                        continue;
                    break;
                case "离线":
                    if (res is null || res.IsOnline || res.Status == CheckStatus.Unknown)
                        continue;
                    break;
            }

            if (hasLatency)
            {
                if (res is not { IsOnline: true })
                    continue;
                if (criteria.LatencyMin is not null && res.LatencyMs < criteria.LatencyMin.Value)
                    continue;
                if (criteria.LatencyMax is not null && res.LatencyMs > criteria.LatencyMax.Value)
                    continue;
            }

            if (hasQuery)
            {
                var q = criteria.Query;
                var hit = string.IsNullOrEmpty(c.SearchBlob)
                    ? Contains(c.Name, q) || Contains(c.RawName, q) || Contains(c.Id, q) ||
                      Contains(c.Country, q) || Contains(c.CountryCode, q) ||
                      Contains(c.CategoryText, q) || Contains(c.Language, q)
                    : c.SearchBlob.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!hit)
                    continue;
            }

            list.Add(c);
        }

        token.ThrowIfCancellationRequested();

        if (sortColumn is not null)
        {
            IEnumerable<Channel> sorted = sortColumn switch
            {
                "Name" => OrderByKey(list, c => c.Name, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Country" => OrderByKey(list, c => c.CountryDisplay, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Category" => OrderByKey(list, c => c.CategoryText, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Status" => OrderByKey(list, c => StatusRank(results, c), sortAscending),
                "Latency" => OrderByKey(list, c => LatencyRank(results, c), sortAscending),
                _ => list
            };
            return sorted.Take(MaxVisibleRows).ToList();
        }

        if (criteria.SortByLatency)
            return list.OrderBy(c => LatencyRank(results, c))
                .ThenBy(c => c.CountryRank).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxVisibleRows).ToList();

        // 默认顺序：按 CountryRank 分 5 桶填充，达到 MaxVisibleRows 后跳过剩余桶的排序。
        var buckets = new List<Channel>[5];
        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];
            var rank = c.CountryRank;
            (buckets[rank] ??= new List<Channel>()).Add(c);
        }

        var ordered = new List<Channel>(Math.Min(list.Count, MaxVisibleRows));
        for (var rank = 0; rank < buckets.Length && ordered.Count < MaxVisibleRows; rank++)
        {
            var bucket = buckets[rank];
            if (bucket is null || bucket.Count == 0)
                continue;

            if (rank < 4)
            {
                bucket.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            }
            else
            {
                bucket.Sort((a, b) =>
                {
                    var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.CountryDisplay, b.CountryDisplay);
                    return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                });
            }

            var take = Math.Min(bucket.Count, MaxVisibleRows - ordered.Count);
            for (var i = 0; i < take; i++)
                ordered.Add(bucket[i]);
        }

        return ordered;
    }

    private static bool Contains(string? source, string query) =>
        !string.IsNullOrEmpty(source) && source.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 测活顺序：中国大陆 → 中国香港 → 中国台湾 → 中国澳门 → 其它国家。
    /// 「开始检测」按此顺序扫描全部频道，让中国频道的结果先出来。
    /// </summary>
    public static List<Channel> OrderForChecking(IEnumerable<Channel> channels) =>
        channels.OrderBy(c => c.CountryRank)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>国家优先级：中国大陆 → 中国香港 → 中国台湾 → 中国澳门 → 其它按名称。</summary>
    public static int CountryRank(Channel channel) => channel.CountryRank;

    private static IOrderedEnumerable<Channel> OrderByKey<TKey>(
        IEnumerable<Channel> query, Func<Channel, TKey> key, bool ascending, IComparer<TKey>? comparer = null) =>
        ascending
            ? (comparer is null ? query.OrderBy(key) : query.OrderBy(key, comparer))
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            : (comparer is null ? query.OrderByDescending(key) : query.OrderByDescending(key, comparer))
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>状态排序：在线 &lt; HTTP错误 &lt; 超时 &lt; 网络错误 &lt; 地址无效 &lt; 未检测。</summary>
    public static int StatusRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        results.TryGetValue(channel.Key, out var result)
            ? result.Status switch
            {
                CheckStatus.Online => 0,
                CheckStatus.HttpError => 1,
                CheckStatus.Timeout => 2,
                CheckStatus.NetworkError => 3,
                CheckStatus.InvalidUrl => 4,
                _ => 5
            }
            : 5;

    /// <summary>延迟排序：未在线/未检测排最后。</summary>
    public static long LatencyRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        results.TryGetValue(channel.Key, out var result) && result.IsOnline
            ? result.LatencyMs
            : long.MaxValue;
}
