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
        CancellationToken token,
        Func<string, int>? stabilityPenaltyProvider = null)
    {
        var list = new List<Channel>(Math.Min(source.Count, 1024));
        // 收藏夹模式：source 已是收藏集，忽略国家/分类/语言/状态等全部筛选，
        // 但【搜索关键词仍然生效】——输入关键字就是在收藏夹里找台。
        if (criteria.IgnoreAllFilters)
        {
            bool favHasQuery = !string.IsNullOrWhiteSpace(criteria.Query);
            for (var i = 0; i < source.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var c = source[i];
                if (favHasQuery && !MatchesQuery(c, criteria.Query)) continue;
                list.Add(c);
            }
            return SortAndTake(list, results, criteria, sortColumn, sortAscending, token);
        }

        var hasQuery = !string.IsNullOrWhiteSpace(criteria.Query);
        // 有搜索词时忽略国家/地区勾选，对全部数据搜索（仍受分类与语言约束）。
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

            if (hasQuery && !MatchesQuery(c, criteria.Query))
                continue;

            list.Add(c);
        }

        token.ThrowIfCancellationRequested();
        return SortAndTake(list, results, criteria, sortColumn, sortAscending, token, stabilityPenaltyProvider);
    }

    /// <summary>关键字匹配（对全部字段或缓存的 SearchBlob），收藏夹与普通列表共用。</summary>
    private static bool MatchesQuery(Channel c, string q) =>
        string.IsNullOrEmpty(c.SearchBlob)
            ? Contains(c.Name, q) || Contains(c.RawName, q) || Contains(c.Id, q) ||
              Contains(c.Country, q) || Contains(c.CountryCode, q) ||
              Contains(c.CategoryText, q) || Contains(c.Language, q)
            : c.SearchBlob.Contains(q, StringComparison.OrdinalIgnoreCase);

    /// <summary>对已筛出的频道套用排序与 5000 行上限。</summary>
    private static List<Channel> SortAndTake(
        List<Channel> list,
        IReadOnlyDictionary<string, CheckResult> results,
        FilterCriteria criteria,
        string? sortColumn,
        bool sortAscending,
        CancellationToken token,
        Func<string, int>? stabilityPenaltyProvider = null)
    {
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
                .ThenBy(c => stabilityPenaltyProvider?.Invoke(c.Url) ?? 0)
                .ThenBy(c => c.CountryRank).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxVisibleRows).ToList();

        // 默认顺序：按 CountryRank 分 5 桶填充，达到 MaxVisibleRows 后跳过剩余桶的排序。
        var useOnlineRanking = criteria.PrioritizeOnline && (results.Count > 0 || stabilityPenaltyProvider is not null);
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

            bucket.Sort((a, b) =>
            {
                if (useOnlineRanking)
                {
                    var availCmp = AvailabilityRank(results, a).CompareTo(AvailabilityRank(results, b));
                    if (availCmp != 0)
                        return availCmp;
                    var penA = stabilityPenaltyProvider?.Invoke(a.Url) ?? 0;
                    var penB = stabilityPenaltyProvider?.Invoke(b.Url) ?? 0;
                    var penCmp = penA.CompareTo(penB);
                    if (penCmp != 0)
                        return penCmp;
                    var latCmp = LatencyRank(results, a).CompareTo(LatencyRank(results, b));
                    if (latCmp != 0)
                        return latCmp;
                }

                if (rank >= 4)
                {
                    var countryCmp = StringComparer.OrdinalIgnoreCase.Compare(a.CountryDisplay, b.CountryDisplay);
                    if (countryCmp != 0)
                        return countryCmp;
                }
                return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });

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

    /// <summary>可用性分桶：在线(0) &lt; 未检测(1) &lt; 离线/失效(2)。</summary>
    public static int AvailabilityRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel)
    {
        if (!results.TryGetValue(channel.Key, out var result) || result.Status == CheckStatus.Unknown)
            return 1;
        return result.IsOnline ? 0 : 2;
    }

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
