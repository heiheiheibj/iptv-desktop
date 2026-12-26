using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class ChannelListFilterTests
{
    private static Channel Channel(string name, string id, string country = "其他", string code = "",
        string[]? categories = null, string language = "其他") =>
        new()
        {
            Name = name,
            Id = id,
            Url = $"http://example.com/{id}",
            Country = country,
            CountryCode = code,
            Language = language,
            Categories = categories is null ? new List<string>() : categories.ToList()
        };

    private static CheckResult Online(long latencyMs) => new()
    {
        Status = CheckStatus.Online,
        LatencyMs = latencyMs,
        CheckedAtUtc = DateTimeOffset.UtcNow
    };

    private static CheckResult Offline(CheckStatus status) => new()
    {
        Status = status,
        CheckedAtUtc = DateTimeOffset.UtcNow
    };

    private static Dictionary<string, CheckResult> Results(params (Channel c, CheckResult r)[] pairs) =>
        pairs.ToDictionary(p => p.c.LineKey, p => p.r, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void FilterAndSort_NoCriteria_ReturnsAllInCountryRankOrder()
    {
        var channels = new[]
        {
            Channel("US-1", "us1", "美国", "US"),
            Channel("TW-1", "tw1", "中国台湾", "TW"),
            Channel("MO-1", "mo1", "中国澳门", "MO"),
            Channel("CN-1", "cn1", "中国大陆", "CN"),
            Channel("HK-1", "hk1", "中国香港", "HK"),
        };

        var result = ChannelListFilter.FilterAndSort(
            channels, new Dictionary<string, CheckResult>(), new FilterCriteria(), null, true, CancellationToken.None);

        // 优先级：中国大陆 → 中国香港 → 中国台湾 → 中国澳门 → 其它国家。
        Assert.Equal(new[] { "cn1", "hk1", "tw1", "mo1", "us1" }, result.Select(c => c.Id));
    }

    [Fact]
    public void CountryRank_ChinaRegionsOrderedOthersLast()
    {
        Assert.Equal(0, ChannelListFilter.CountryRank(Channel("a", "a", "中国大陆", "CN")));
        Assert.Equal(1, ChannelListFilter.CountryRank(Channel("a", "a", "中国香港", "HK")));
        Assert.Equal(2, ChannelListFilter.CountryRank(Channel("a", "a", "中国台湾", "TW")));
        Assert.Equal(3, ChannelListFilter.CountryRank(Channel("a", "a", "中国澳门", "MO")));
        Assert.Equal(4, ChannelListFilter.CountryRank(Channel("a", "a", "美国", "US")));
        // 国家名与代码任一命中即可。
        Assert.Equal(0, ChannelListFilter.CountryRank(Channel("a", "a", "unknown", "CN")));
    }

    [Fact]
    public void OrderForChecking_PutsChinaRegionsFirst()
    {
        var channels = new[]
        {
            Channel("US-1", "us1", "美国", "US"),
            Channel("MO-1", "mo1", "中国澳门", "MO"),
            Channel("TW-1", "tw1", "中国台湾", "TW"),
            Channel("CN-2", "cn2", "中国大陆", "CN"),
            Channel("HK-1", "hk1", "中国香港", "HK"),
            Channel("CN-1", "cn1", "中国大陆", "CN")
        };

        var result = ChannelListFilter.OrderForChecking(channels);

        Assert.Equal(new[] { "cn1", "cn2", "hk1", "tw1", "mo1", "us1" }, result.Select(c => c.Id));
    }

    [Fact]
    public void FilterAndSort_CountryCategoryLanguageAndQuery_Combined()
    {
        var c1 = Channel("央视新闻", "cctv", "中国大陆", "CN", new[] { "News" }, "中文");
        var c2 = Channel("BBC World", "bbc", "英国", "GB", new[] { "News" }, "英文");
        var c3 = Channel("凤凰中文", "phoenix", "中国香港", "HK", new[] { "Movies" }, "中文");

        var criteria = new FilterCriteria();
        criteria.Countries.Add("中国大陆");
        criteria.Categories.Add("新闻"); // TranslatedCategories
        criteria.Query = "央视";

        var result = ChannelListFilter.FilterAndSort(
            new[] { c1, c2, c3 }, new Dictionary<string, CheckResult>(), criteria, null, true, CancellationToken.None);

        Assert.Equal(new[] { "cctv" }, result.Select(c => c.Id));
    }

    [Fact]
    public void FilterAndSort_StatusFilter()
    {
        var online = Channel("a", "a");
        var timeout = Channel("b", "b");
        var unknown = Channel("c", "c");
        var channels = new[] { online, timeout, unknown };
        var results = Results((online, Online(100)), (timeout, Offline(CheckStatus.Timeout)));

        var onlineCriteria = new FilterCriteria { StatusFilter = "在线" };
        var result = ChannelListFilter.FilterAndSort(channels, results, onlineCriteria, null, true, CancellationToken.None);
        Assert.Equal(new[] { "a" }, result.Select(c => c.Id));

        var offlineCriteria = new FilterCriteria { StatusFilter = "离线" };
        result = ChannelListFilter.FilterAndSort(channels, results, offlineCriteria, null, true, CancellationToken.None);
        Assert.Equal(new[] { "b" }, result.Select(c => c.Id));

        var uncheckedCriteria = new FilterCriteria { StatusFilter = "未检测" };
        result = ChannelListFilter.FilterAndSort(channels, results, uncheckedCriteria, null, true, CancellationToken.None);
        Assert.Equal(new[] { "c" }, result.Select(c => c.Id));
    }

    [Fact]
    public void FilterAndSort_LatencyRange_ExcludesOfflineAndOutOfRange()
    {
        var fast = Channel("fast", "fast");
        var slow = Channel("slow", "slow");
        var offline = Channel("off", "off");
        var channels = new[] { fast, slow, offline };
        var results = Results((fast, Online(100)), (slow, Online(900)), (offline, Offline(CheckStatus.Timeout)));

        var criteria = new FilterCriteria { LatencyMin = 50, LatencyMax = 500 };
        var result = ChannelListFilter.FilterAndSort(channels, results, criteria, null, true, CancellationToken.None);

        Assert.Equal(new[] { "fast" }, result.Select(c => c.Id));
    }

    [Fact]
    public void FilterAndSort_SortByStatusThenLatency()
    {
        var online = Channel("a", "a");
        var timeout = Channel("b", "b");
        var uncheckedCh = Channel("c", "c");
        var channels = new[] { uncheckedCh, timeout, online };
        var results = Results((online, Online(500)), (timeout, Offline(CheckStatus.Timeout)));

        var byStatus = ChannelListFilter.FilterAndSort(channels, results, new FilterCriteria(), "Status", true, CancellationToken.None);
        Assert.Equal(new[] { "a", "b", "c" }, byStatus.Select(c => c.Id));

        var byLatency = ChannelListFilter.FilterAndSort(channels, results, new FilterCriteria(), "Latency", true, CancellationToken.None);
        // 未在线的排最后。
        Assert.Equal("a", byLatency[0].Id);
        Assert.Equal(long.MaxValue, ChannelListFilter.LatencyRank(results, uncheckedCh));
    }

    [Fact]
    public void FilterAndSort_OnlyOnline_ExcludesUnchecked()
    {
        var online = Channel("a", "a");
        var uncheckedCh = Channel("b", "b");
        var results = Results((online, Online(100)));

        var criteria = new FilterCriteria { OnlyOnline = true };
        var result = ChannelListFilter.FilterAndSort(new[] { online, uncheckedCh }, results, criteria, null, true, CancellationToken.None);

        Assert.Equal(new[] { "a" }, result.Select(c => c.Id));
    }

    [Fact]
    public void FilterAndSort_TruncatesToMaxVisibleRows()
    {
        var channels = Enumerable.Range(0, ChannelListFilter.MaxVisibleRows + 10)
            .Select(i => Channel($"ch{i:00000}", $"id{i:00000}"))
            .ToArray();

        var result = ChannelListFilter.FilterAndSort(
            channels, new Dictionary<string, CheckResult>(), new FilterCriteria(), null, true, CancellationToken.None);

        Assert.Equal(ChannelListFilter.MaxVisibleRows, result.Count);
    }

    [Fact]
    public void FilterAndSort_CancelledToken_Throws()
    {
        var channels = new[] { Channel("a", "a") };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            ChannelListFilter.FilterAndSort(channels, new Dictionary<string, CheckResult>(), new FilterCriteria(), null, true, cts.Token));
    }

    [Fact]
    public void Channel_CachedKeyAndCountryRank_InvalidateOnMutation()
    {
        var ch = new Channel
        {
            Id = "",
            Url = "  http://example.com/1  ",
            Country = "美国",
            CountryCode = "US"
        };
        Assert.Equal("url:http://example.com/1", ch.Key);
        Assert.Equal(4, ch.CountryRank);

        ch.Id = " cctv1 ";
        ch.Country = "中国大陆";
        ch.CountryCode = "CN";
        Assert.Equal("cctv1", ch.Key);
        Assert.Equal(0, ch.CountryRank);
    }

    [Fact]
    public void FilterAndSort_QueryIgnoresSelectedCountries_ButEnforcesCategoryAndLanguage()
    {
        var cn = Channel("央视新闻", "cctv", "中国大陆", "CN", new[] { "News" }, "中文");
        var ukNews = Channel("BBC World", "bbc", "英国", "GB", new[] { "News" }, "英文");
        var ukSports = Channel("BBC Sport", "bbcs", "英国", "GB", new[] { "Sports" }, "英文");

        var criteria = new FilterCriteria { Query = "BBC" };
        criteria.Countries.Add("中国大陆"); // 搜索有内容时应跨地区全局匹配
        criteria.Categories.Add("新闻");
        criteria.Languages.Add("英文");

        var result = ChannelListFilter.FilterAndSort(
            new[] { cn, ukNews, ukSports },
            new Dictionary<string, CheckResult>(),
            criteria, null, true, CancellationToken.None);

        Assert.Equal(new[] { "bbc" }, result.Select(c => c.Id));
    }

    [Fact]
    public void FilterAndSort_IgnoreAllFilters_ListsEveryFavoriteRegardlessOfCriteria()
    {
        var cnFav = Channel("央视新闻", "cctv", "中国大陆", "CN", new[] { "News" }, "中文");
        var jpFav = Channel("NHK World", "nhk", "日本", "JP", new[] { "News" }, "英文");
        var jpAnime = Channel("Tokyo MX", "mx", "日本", "JP", new[] { "Animation" }, "日文");

        // 收藏夹模式：国家/分类/语言等勾选全部失效，但搜索关键词仍生效。
        var criteria = new FilterCriteria { IgnoreAllFilters = true, IgnoreCountries = true };
        criteria.Countries.Add("中国大陆");
        criteria.Categories.Add("新闻");
        criteria.Languages.Add("日文");
        criteria.Query = "NHK"; // 关键词在收藏夹内仍然生效

        var result = ChannelListFilter.FilterAndSort(
            new[] { cnFav, jpFav, jpAnime },
            new Dictionary<string, CheckResult>(),
            criteria, null, true, CancellationToken.None);

        Assert.Equal(new[] { "nhk" }, result.Select(c => c.Id));

        // 无关键词时列出全部收藏（不受国家/分类/语言勾选影响）。
        criteria.Query = "";
        var all = ChannelListFilter.FilterAndSort(
            new[] { cnFav, jpFav, jpAnime },
            new Dictionary<string, CheckResult>(),
            criteria, null, true, CancellationToken.None);
        Assert.Equal(new[] { "cctv", "mx", "nhk" }, all.Select(c => c.Id).OrderBy(x => x));
    }

    [Fact]
    public void FilterAndSort_UnindexedChannelMatchesUrlAndOriginalCategory()
    {
        var channel = Channel("News", "station", categories: ["Sports"]);
        foreach (var query in new[] { "example.com/station", "Sports" })
        {
            var list = ChannelListFilter.FilterAndSort([channel], Results(), new FilterCriteria { Query = query },
                null, true, CancellationToken.None);
            Assert.Same(channel, Assert.Single(list));
        }
    }

    [Fact]
    public void FilterAndSort_DescendingLatencyKeepsUnmeasuredEntriesLast()
    {
        var fast = Channel("Fast", "fast");
        var slow = Channel("Slow", "slow");
        var unknown = Channel("Unknown", "unknown");
        var sorted = ChannelListFilter.FilterAndSort([fast, unknown, slow],
            Results((fast, Online(10)), (slow, Online(100))), new FilterCriteria(), "Latency", false, CancellationToken.None);
        Assert.Equal(new[] { slow, fast, unknown }, sorted);
    }

    [Fact]
    public void FilterAndSort_EvaluatesStabilityOncePerChannel()
    {
        var channels = Enumerable.Range(0, 100)
            .Select(i => Channel($"Channel {i}", i.ToString())).ToArray();
        var lookups = 0;
        var sorted = ChannelListFilter.FilterAndSort(channels, Results(), new FilterCriteria(),
            null, true, CancellationToken.None, _ => { lookups++; return 0; });
        Assert.Equal(channels.Length, sorted.Count);
        Assert.Equal(channels.Length, lookups);
    }

    [Fact]
    public void FilterAndSort_FavoritesUsePlaybackStabilityForDefaultRanking()
    {
        var flaky = Channel("A", "flaky");
        var stable = Channel("B", "stable");
        var sorted = ChannelListFilter.FilterAndSort([flaky, stable],
            Results((flaky, Online(50)), (stable, Online(100))), new FilterCriteria { IgnoreAllFilters = true },
            null, true, CancellationToken.None, url => url == flaky.Url ? 3 : 0);
        Assert.Equal(new[] { stable, flaky }, sorted);
    }

    [Fact]
    public void FilterAndSort_DefaultOrder_PrioritizesOnlineLowLatencyAndLowPenalty()
    {
        var offline = Channel("A-Offline", "off", "中国大陆", "CN");
        var slowOnline = Channel("B-SlowOnline", "slow", "中国大陆", "CN");
        var penalizedFast = Channel("C-StalledFast", "stalled", "中国大陆", "CN");
        var healthyFast = Channel("D-HealthyFast", "fast", "中国大陆", "CN");
        var uncheckedCh = Channel("E-Unchecked", "unk", "中国大陆", "CN");

        var results = Results(
            (offline, Offline(CheckStatus.Timeout)),
            (slowOnline, Online(600)),
            (penalizedFast, Online(80)),
            (healthyFast, Online(120)));

        var tracker = new ChannelStabilityTracker();
        tracker.RecordFailure(penalizedFast.Url);

        var sorted = ChannelListFilter.FilterAndSort(
            new[] { offline, slowOnline, penalizedFast, healthyFast, uncheckedCh },
            results,
            new FilterCriteria(),
            null,
            true,
            CancellationToken.None,
            url => tracker.GetPenalty(url));

        Assert.Equal(new[] { "fast", "slow", "stalled", "unk", "off" }, sorted.Select(c => c.Id));
    }
}
