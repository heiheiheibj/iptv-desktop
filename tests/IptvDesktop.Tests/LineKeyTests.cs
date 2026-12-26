using System.Net;
using System.Net.Http;
using IptvDesktop.Controllers;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public sealed class LineKeyTests
{
    [Fact]
    public void LineKey_UsesUrlAndHeaders_WhileEpgKeyStaysTvgId()
    {
        var first = new Channel
        {
            Id = "cctv1",
            Url = "https://a.example/live",
            Headers = new Dictionary<string, string> { ["User-Agent"] = "one" }
        };
        var second = new Channel
        {
            Id = "cctv1",
            Url = "https://b.example/live",
            Headers = new Dictionary<string, string> { ["User-Agent"] = "one" }
        };
        var headerVariant = new Channel
        {
            Id = "cctv1",
            Url = first.Url,
            Headers = new Dictionary<string, string> { ["User-Agent"] = "two" }
        };

        Assert.Equal("cctv1", first.Key);
        Assert.NotEqual(first.LineKey, second.LineKey);
        Assert.NotEqual(first.LineKey, headerVariant.LineKey);
    }

    [Fact]
    public void TimeShiftKey_IsolatesOtherRequestHeaders()
    {
        var uri = new Uri("https://example.test/live");
        var first = new Dictionary<string, string> { ["X-Region"] = "east" };
        var second = new Dictionary<string, string> { ["X-Region"] = "west" };
        Assert.NotEqual(TimeShiftCache.BuildKey(uri, first), TimeShiftCache.BuildKey(uri, second));
    }

    [Fact]
    public async Task Catalog_LoadKeepsSameTvgIdOnDifferentLines()
    {
        const string m3u = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"same\",Same\nhttps://a.example/live\n" +
            "#EXTINF:-1 tvg-id=\"same\",Same\nhttps://b.example/live\n";
        using var http = new HttpClient(new StaticHandler(m3u));
        var service = new CatalogService(http, () => true, () => null, _ => true);

        var catalog = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Equal(2, catalog.Channels.Count);
        Assert.Equal(2, catalog.Channels.Select(c => c.LineKey).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Catalog_LoadKeepsSameUrlWhenHeadersDiffer()
    {
        const string m3u = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"same\",Same\n" +
            "#EXTVLCOPT:http-user-agent=one\n" +
            "https://a.example/live\n" +
            "#EXTINF:-1 tvg-id=\"same\",Same\n" +
            "#EXTVLCOPT:http-user-agent=two\n" +
            "https://a.example/live\n";
        using var http = new HttpClient(new StaticHandler(m3u));
        var service = new CatalogService(http, () => true, () => null, _ => true);

        var catalog = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Equal(2, catalog.Channels.Count);
        Assert.Equal(new[] { "one", "two" }, catalog.Channels.Select(c => c.Headers["User-Agent"]).OrderBy(x => x));
    }

    [Fact]
    public void CheckController_MigratesLegacyTvgIdResultToLineKey()
    {
        var file = $"test-line-migrate-{Guid.NewGuid():N}.json";
        var path = CacheStore.PathFor(file);
        try
        {
            using var http = new HttpClient();
            var checker = new ChannelChecker(http, checkFile: file);
            var controller = new CheckController(checker, () => false, (_, _, _) => { });
            var channel = new Channel { Id = "legacy", Url = "https://example.test/live" };
            controller.Results[channel.Key] = new CheckResult { Status = CheckStatus.Online };

            Assert.Equal(1, controller.MigrateToCatalog(new[] { channel }));
            Assert.True(controller.Results.ContainsKey(channel.LineKey));
            Assert.False(controller.Results.ContainsKey(channel.Key));
            Assert.True(controller.TryGetResult(channel)!.IsOnline);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameId_CompletionOrderCannotChangeLineResults(bool onlineFirst)
    {
        var file = $"test-order-{Guid.NewGuid():N}.json";
        var a = new Channel { Id = "same", Url = "https://a.example/live" };
        var b = new Channel { Id = "same", Url = "https://b.example/live" };
        var live = new System.Collections.Concurrent.ConcurrentDictionary<string, CheckResult>();
        live[a.Key] = new() { Status = CheckStatus.Online, CheckedAtUtc = DateTimeOffset.UtcNow };
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new OrderedHandler(onlineFirst, blocked, release));
        var checker = new ChannelChecker(http, () => true, file);
        try
        {
            var scan = checker.CheckAsync([a, b], 2, 5000, live, freshTtl: ChannelChecker.FreshTtl);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var first = onlineFirst ? a : b;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (!live.ContainsKey(first.LineKey))
                await Task.Delay(5, limit.Token);
            Assert.Single(live);
            release.SetResult();
            var result = await scan;
            Assert.Equal(2, result.Count);
            Assert.True(result[a.LineKey].IsOnline);
            Assert.Equal(CheckStatus.Timeout, result[b.LineKey].Status);
            var reloaded = checker.LoadCached().Results;
            Assert.True(reloaded[a.LineKey].IsOnline);
            Assert.Equal(CheckStatus.Timeout, reloaded[b.LineKey].Status);
            Assert.DoesNotContain(a.Key, reloaded.Keys);
        }
        finally
        {
            release.TrySetResult();
            File.Delete(CacheStore.PathFor(file));
        }
    }

    private sealed class OrderedHandler(bool onlineFirst, TaskCompletionSource blocked, TaskCompletionSource release)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool online = request.RequestUri!.Host == "a.example";
            if (online != onlineFirst)
            {
                blocked.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            if (!online)
                throw new TaskCanceledException("模拟超时");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xff, 0xf1, 0x50, 0x80]) };
        }
    }

    [Fact]
    public async Task AmbiguousLegacyKeys_AreNotUsedForFilteringSubsetOrSingleChecks()
    {
        var a = new Channel { Id = "same", Url = "https://example.test/live" };
        var b = new Channel { Id = "same", Url = a.Url, Headers = new() { ["User-Agent"] = "two" } };
        var file = $"test-subset-{Guid.NewGuid():N}.json";
        using var http = new HttpClient(new StaticHandler("<html>login</html>"));
        var checker = new ChannelChecker(http, () => true, file);
        var controller = new CheckController(checker, () => false, (_, _, _) => { });
        try
        {
            var stale = new CheckResult { Status = CheckStatus.Online, CheckedAtUtc = DateTimeOffset.UtcNow };
            controller.Results[a.Key] = controller.Results["url:" + a.Url] = stale;
            Assert.Null(controller.TryGetResult(a));
            Assert.Equal(1, ChannelListFilter.AvailabilityRank(controller.Results, a));
            Assert.False(controller.AreAllFresh([b]));
            Assert.Equal(0, controller.MigrateToCatalog([a, b]));
            Assert.Empty(controller.Results);
            Assert.Empty(checker.LoadCached().Results);

            controller.Results[a.Key] = stale;
            await checker.CheckAsync([a], 1, 1000, controller.Results, freshTtl: ChannelChecker.FreshTtl);
            Assert.Equal(CheckStatus.InvalidContent, controller.TryGetResult(a)!.Status);
            Assert.Null(controller.TryGetResult(b));
            Assert.Single(controller.Results);
            await checker.CheckOneAndQueueSaveAsync(b, 1000, controller.Results);
            checker.FlushPendingSave();
            var saved = checker.LoadCached().Results;
            Assert.Equal(2, saved.Count);
            Assert.All(saved, p => Assert.True(Channel.IsLineKey(p.Key)));
        }
        finally { File.Delete(CacheStore.PathFor(file)); }
    }

    [Fact]
    public void FavoritesAndHistory_ReloadOnlyTheSelectedLine()
    {
        var a = new Channel { Id = "same", Url = "https://a.example/live" };
        var b = new Channel { Id = "same", Url = "https://b.example/live" };
        var favorites = $"test-favorite-{Guid.NewGuid():N}.json";
        var history = $"test-history-{Guid.NewGuid():N}.json";
        try
        {
            new FavoriteStore(favorites).Toggle(b.LineKey);
            var recent = new HistoryStore(history);
            recent.Add(b.LineKey, "B");
            recent.Flush();
            var saved = new FavoriteStore(favorites);
            saved.MigrateToCatalog([a, b]);
            Assert.False(saved.Contains(a.LineKey));
            Assert.True(saved.Contains(b.LineKey));
            var reloaded = new HistoryStore(history);
            reloaded.MigrateToCatalog([a, b]);
            Assert.Equal(b.LineKey, Assert.Single(reloaded.Keys));
        }
        finally
        {
            File.Delete(CacheStore.PathFor(favorites));
            File.Delete(CacheStore.PathFor(history));
        }
    }

    private sealed class StaticHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
    }
}
