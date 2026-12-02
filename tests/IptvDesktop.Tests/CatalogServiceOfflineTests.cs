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
