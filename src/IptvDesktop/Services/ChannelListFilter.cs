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
        Func<string, int>? stabilityPenaltyProvider = null,
        Func<Channel, int>? stabilityChannelPenaltyProvider = null)
        => FilterWithCount(source, results, criteria, sortColumn, sortAscending, token,
            stabilityPenaltyProvider, stabilityChannelPenaltyProvider).Rows;

    internal static (List<Channel> Rows, int Matched) FilterWithCount(
        IReadOnlyList<Channel> source,
        IReadOnlyDictionary<string, CheckResult> results,
        FilterCriteria criteria,
        string? sortColumn,
        bool sortAscending,
        CancellationToken token,
        Func<string, int>? stabilityPenaltyProvider = null,
        Func<Channel, int>? stabilityChannelPenaltyProvider = null)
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
            return (SortAndTake(list, results, criteria, sortColumn, sortAscending, token,
                stabilityPenaltyProvider, stabilityChannelPenaltyProvider), list.Count);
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

            TryGetResult(results, c, out var res);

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
        return (SortAndTake(list, results, criteria, sortColumn, sortAscending, token,
            stabilityPenaltyProvider, stabilityChannelPenaltyProvider), list.Count);
    }

    /// <summary>关键字匹配（对全部字段或缓存的 SearchBlob），收藏夹与普通列表共用。</summary>
    private static bool MatchesQuery(Channel c, string q) =>
        string.IsNullOrEmpty(c.SearchBlob)
            ? Contains(c.Name, q) || Contains(c.RawName, q) || Contains(c.Id, q) ||
              Contains(c.Country, q) || Contains(c.CountryCode, q) ||
              Contains(c.CategoryText, q) || Contains(c.Language, q) || Contains(c.Url, q) ||
              c.Categories.Any(category => Contains(category, q))
            : c.SearchBlob.Contains(q, StringComparison.OrdinalIgnoreCase);

    /// <summary>对已筛出的频道套用排序与 5000 行上限。</summary>
    private static List<Channel> SortAndTake(
        List<Channel> list,
        IReadOnlyDictionary<string, CheckResult> results,
        FilterCriteria criteria,
        string? sortColumn,
        bool sortAscending,
        CancellationToken token,
        Func<string, int>? stabilityPenaltyProvider,
        Func<Channel, int>? stabilityChannelPenaltyProvider)
    {
        token.ThrowIfCancellationRequested();
        if (sortColumn is not null)
        {
            IEnumerable<Channel> sorted = sortColumn switch
            {
                "Name" => OrderByKey(list, c => c.Name, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Country" => OrderByKey(list, c => c.CountryDisplay, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Category" => OrderByKey(list, c => c.CategoryText, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Status" => OrderByKey(list, c => StatusRank(results, c), sortAscending),
                "Latency" => OrderByKey(list, c =>
                {
                    var ms = LatencyRank(results, c);
                    return !sortAscending && ms == long.MaxValue ? long.MinValue : ms;
                }, sortAscending),
                _ => list
            };
            return sorted.Take(MaxVisibleRows).ToList();
        }

        if (criteria.SortByLatency)
            return list.OrderBy(c => LatencyRank(results, c))
                .ThenBy(c => stabilityChannelPenaltyProvider?.Invoke(c)
                    ?? stabilityPenaltyProvider?.Invoke(c.Url) ?? 0)
                .ThenBy(c => c.CountryRank).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxVisibleRows).ToList();

        // 默认顺序：按 CountryRank 分 5 桶填充，达到 MaxVisibleRows 后跳过剩余桶的排序。
        var useOnlineRanking = criteria.PrioritizeOnline &&
            (results.Count > 0 || stabilityPenaltyProvider is not null || stabilityChannelPenaltyProvider is not null);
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

            token.ThrowIfCancellationRequested();
            // 测活与播放可能在排序时更新。每个频道只读取一次排序键，避免比较中途改变顺序。
            IOrderedEnumerable<Channel> sorted;
            if (useOnlineRanking)
            {
                sorted = bucket.OrderBy(c =>
                {
                    TryGetResult(results, c, out var result);
                    return (AvailabilityRank(result), stabilityChannelPenaltyProvider?.Invoke(c)
                        ?? stabilityPenaltyProvider?.Invoke(c.Url) ?? 0,
                        result is { IsOnline: true } ? result.LatencyMs : long.MaxValue);
                });
                if (rank >= 4)
                    sorted = sorted.ThenBy(c => c.CountryDisplay, StringComparer.OrdinalIgnoreCase);
                sorted = sorted.ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                sorted = rank >= 4
                    ? bucket.OrderBy(c => c.CountryDisplay, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    : bucket.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase);
            }

            ordered.AddRange(sorted.Take(MaxVisibleRows - ordered.Count));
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
    public static int AvailabilityRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        AvailabilityRank(TryGetResult(results, channel, out var result) ? result : null);

    private static int AvailabilityRank(CheckResult? result) =>
        result is null || result.Status == CheckStatus.Unknown ? 1 : result.IsOnline ? 0 : 2;

    /// <summary>状态排序：在线、HTTP错误、内容无效、超时、网络错误、地址无效、未检测。</summary>
    public static int StatusRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        TryGetResult(results, channel, out var result)
            ? result!.Status switch
            {
                CheckStatus.Online => 0,
                CheckStatus.HttpError => 1,
                CheckStatus.InvalidContent => 2,
                CheckStatus.Timeout => 3,
                CheckStatus.NetworkError => 4,
                CheckStatus.InvalidUrl => 5,
                _ => 6
            }
            : 6;

    /// <summary>延迟排序：未在线/未检测排最后。</summary>
    public static long LatencyRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        TryGetResult(results, channel, out var result) && result!.IsOnline
            ? result.LatencyMs
            : long.MaxValue;

    private static bool TryGetResult(
        IReadOnlyDictionary<string, CheckResult> results,
        Channel channel,
        out CheckResult? result) =>
        results.TryGetValue(channel.LineKey, out result);
}
