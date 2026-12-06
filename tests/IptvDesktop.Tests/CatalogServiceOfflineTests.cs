using System.Net.Http;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class CatalogServiceOfflineTests
{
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
}
