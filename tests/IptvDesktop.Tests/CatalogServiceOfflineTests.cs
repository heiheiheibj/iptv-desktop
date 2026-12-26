using System.Net.Http;
using IptvDesktop.Controllers;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class CatalogServiceOfflineTests
{
    [Theory]
    [InlineData("")]
    [InlineData("<html>Service temporarily unavailable</html>")]
    [InlineData("#EXTM3U\n#EXTINF:-1,Broken\nnot-a-url")]
    public async Task LoadAsync_InvalidSuccessResponseKeepsCacheWithoutWriting(string content)
    {
        using var http = new HttpClient(new StaticResponseHandler(content));
        var cached = new Catalog
        {
            Channels =
            [
                new() { Id = "old", Url = "https://example.test/old" },
                new() { Id = "local", Url = "https://example.test/local", IsCustomImported = true }
            ]
        };
        var writes = 0;
        var service = new CatalogService(http, () => true, () => cached, _ => { writes++; return true; });

        var catalog = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Same(cached, catalog);
        Assert.True(catalog.FromCache);
        Assert.Contains("有效频道", catalog.DegradedReason);
        Assert.Equal(2, catalog.Channels.Count);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task LoadAsync_EmptyPlaylistWithoutCacheReportsFailureAndSkipsSave()
    {
        using var http = new HttpClient(new StaticResponseHandler("#EXTM3U"));
        var writes = 0;
        var service = new CatalogService(http, () => true, () => null, _ => { writes++; return true; });
        var result = await service.LoadAsync("https://example.test/index.m3u");
        Assert.Empty(result.Channels);
        Assert.Contains("暂无缓存", result.DegradedReason);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task SizeLimit_CountsStreamBytesEvenWithIncorrectOrMissingContentLength()
    {
        var data = System.Text.Encoding.UTF8.GetBytes("频道");
        using var exact = new ByteArrayContent(data);
        Assert.Equal("频道", await CatalogService.ReadTextWithLimitAsync(exact, data.Length, default));
        using var understated = new ByteArrayContent(data);
        understated.Headers.ContentLength = 1;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CatalogService.ReadTextWithLimitAsync(understated, data.Length - 1, default));
        using var unknown = new StreamContent(new Unseekable(data));
        Assert.Null(unknown.Headers.ContentLength);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CatalogService.ReadTextWithLimitAsync(unknown, data.Length - 1, default));
    }

    private sealed class Unseekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task CustomImport_RefusesOversizedLocalAndRemoteFilesBeforeSaving()
    {
        var writes = 0;
        using var http = new HttpClient(new OversizedHeaderHandler());
        var service = new CatalogService(http, () => true, () => null, _ => { writes++; return true; });
        var path = Path.Combine(Path.GetTempPath(), $"oversize-{Guid.NewGuid():N}.m3u");
        try
        {
            using (var file = File.Create(path))
                file.SetLength(128L * 1024 * 1024 + 1);
            await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportAndSaveAsync(new Catalog(), path, default));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ImportAndSaveAsync(new Catalog(), "https://example.test/list.m3u", default));
            Assert.Equal(0, writes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task LoadAsync_OversizedRemoteResponseKeepsExistingCache()
    {
        using var http = new HttpClient(new OversizedHeaderHandler());
        var cached = new Catalog
        {
            Channels = [new() { Id = "cached", Url = "https://example.test/cached" }]
        };
        var writes = 0;
        var service = new CatalogService(http, () => true, () => cached, _ => { writes++; return true; });

        var result = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Same(cached, result);
        Assert.True(result.FromCache);
        Assert.Contains("大小上限", result.DegradedReason);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ImportCustomM3uAsync_RejectsOverlappingRefreshAndReleasesStateOnCancel()
    {
        var handler = new WaitingHandler();
        using var http = new HttpClient(handler);
        var writes = 0;
        var service = new CatalogService(http, () => true, () => null, _ => { writes++; return true; });
        var controller = new CatalogController(service, () => false, (_, _, _) => { });
        var import = controller.ImportCustomM3uAsync("https://example.test/source", _ => Assert.Fail("Unexpected merge"));
        try
        {
            Assert.True(controller.IsLoading);
            await controller.LoadAsync(true, _ => { }, _ => Assert.Fail("Unexpected refresh"), _ => { });
            Assert.Equal(1, handler.Calls);
        }
        finally
        {
            controller.CancelAll();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(controller.IsLoading);
        Assert.Empty(controller.GetActiveTasks());
        Assert.Equal(0, writes);
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task LoadAsync_RefreshRetainsCustomEntriesAndReplacesOldPublicSources()
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="new" group-title="News",New
            https://example.test/new
            #EXTINF:-1 tvg-id="other",Public name
            https://example.test/shared
            """;
        using var http = new HttpClient(new StaticResponseHandler(playlist));
        var cached = new Catalog
        {
            Channels =
            [
                new() { Id = "old", Url = "https://example.test/old" },
                new() { Id = "local", Url = "https://example.test/local", IsCustomImported = true },
                new() { Id = "mine", Url = "https://example.test/shared", IsCustomImported = true,
                    Headers = { ["User-Agent"] = "My player" } }
            ]
        };
        Catalog? saved = null;
        var service = new CatalogService(http, () => true, () => cached, c => { saved = c; return true; });
        var result = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Same(result, saved);
        Assert.Equal(3, result.Summary.Total);
        Assert.Equal(2, result.Channels.Count(c => c.IsCustomImported));
        Assert.Equal("My player", result.Channels.Single(c => c.Id == "mine").Headers["User-Agent"]);
        Assert.DoesNotContain(result.Channels, c => c.Id == "old");
        Assert.Equal(1, result.Summary.ByCategory["新闻"]);
        Assert.Equal(1, result.AddedSincePrevious);
        Assert.Equal(1, result.RemovedSincePrevious);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportCustomM3uAsync_PublishesUpdatedSummaryOnlyAfterSave(bool canSave)
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="new.cn" group-title="News;Sports",New
            https://example.test/new
            """;
        using var http = new HttpClient(new StaticResponseHandler(playlist));
        var service = new CatalogService(http, () => true, () => null, _ => canSave);
        var controller = new CatalogController(service, () => false, (_, _, _) => { });
        var original = new Catalog { Channels = [new() { Id = "old", Url = "https://example.test/old" }] };
        controller.SetInitialCatalog(original);
        Catalog? merged = null;
        var import = controller.ImportCustomM3uAsync("https://example.test/list", c => merged = c);
        if (canSave)
        {
            Assert.Equal(1, await import);
            Assert.Same(merged, controller.CurrentCatalog);
            Assert.Equal(2, merged!.Summary.Total);
            Assert.Equal(1, merged.Summary.ByCategory["新闻"]);
            Assert.Equal(1, merged.Summary.ByCountry["中国大陆地区"]);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => import);
            Assert.Same(original, controller.CurrentCatalog);
            Assert.Null(merged);
        }
        Assert.False(controller.IsLoading);
    }

    [Fact]
    public async Task LoadAsync_OfflineWithoutCache_ReturnsEmptyCatalogWithoutHttp()
    {
        var handler = new ThrowingHandler();
        using var http = new HttpClient(handler);
        var service = new CatalogService(http, () => false, () => null);

        var catalog = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Empty(catalog.Channels);
        Assert.NotNull(catalog.DegradedReason);
        Assert.Contains("离线", catalog.DegradedReason!, StringComparison.Ordinal);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task LoadAsync_OfflineWithCache_ReturnsCacheWithoutHttp()
    {
        var handler = new ThrowingHandler();
        using var http = new HttpClient(handler);
        var cached = new Catalog
        {
            Channels = new List<Channel>
            {
                new() { Id = "cached", Name = "Cached", Url = "https://example.test/live.m3u8" }
            }
        };
        var service = new CatalogService(http, () => false, () => cached);

        var catalog = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Single(catalog.Channels);
        Assert.True(catalog.FromCache);
        Assert.NotNull(catalog.DegradedReason);
        Assert.Contains("离线", catalog.DegradedReason!, StringComparison.Ordinal);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void LoadCached_MigratesOldChinaCountryName()
    {
        var cached = new Catalog
        {
            Channels = new List<Channel>
            {
                new() { Id = "cn", Name = "CCTV-1", Country = "中国", Url = "https://example.test/live.m3u8" }
            }
        };
        using var http = new HttpClient();
        var service = new CatalogService(http, () => false, () => cached);

        var result = service.LoadCached();

        Assert.NotNull(result);
        Assert.Equal("中国大陆地区", result!.Channels[0].Country);
        Assert.Contains("中国大陆地区", result.Channels[0].SearchBlob, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_OnlineFailureWithoutCache_ReturnsEmptyCatalogInsteadOfThrowing()
    {
        var handler = new ThrowingHandler();
        using var http = new HttpClient(handler);
        var service = new CatalogService(http, () => true, () => null);

        var catalog = await service.LoadAsync("https://example.test/index.m3u");

        Assert.Empty(catalog.Channels);
        Assert.NotNull(catalog.DegradedReason);
        Assert.Contains("失败", catalog.DegradedReason!, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/playlist.m3u")]
    [InlineData("http://localhost:8080/playlist.m3u")]
    [InlineData("http://192.168.1.10/playlist.m3u")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[::1]:8080/playlist.m3u")]
    public async Task MergeCustomM3uAsync_BlocksLoopbackPrivateAndMetadataUrls(string ssrfUrl)
    {
        var handler = new ThrowingHandler();
        using var http = new HttpClient(handler);
        var service = new CatalogService(http, () => true, () => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.MergeCustomM3uAsync(new Catalog(), ssrfUrl));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task MergeCustomM3uAsync_RemotePlaylistSkipsInternalSsrfChannels()
    {
        const string m3u = """
            #EXTM3U
            #EXTINF:-1,BadLocal
            http://127.0.0.1:11434/api/tags
            #EXTINF:-1,BadLan
            http://192.168.1.1/admin
            #EXTINF:-1,GoodPublic
            https://example.test/live.m3u8
            """;
        var handler = new StaticResponseHandler(m3u);
        using var http = new HttpClient(handler);
        var service = new CatalogService(http, () => true, () => null);

        var (channels, added, _) = await service.MergeCustomM3uAsync(new Catalog(), "https://example.test/sub.m3u");

        Assert.Equal(1, added);
        Assert.Single(channels);
        Assert.Equal("https://example.test/live.m3u8", channels[0].Url);
    }

    private sealed class StaticResponseHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("network unavailable");
        }
    }

    private sealed class OversizedHeaderHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U")
            };
            response.Content.Headers.ContentLength = 33L * 1024 * 1024;
            return Task.FromResult(response);
        }
    }
}
