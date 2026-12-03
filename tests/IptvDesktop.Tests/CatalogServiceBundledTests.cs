using System.Net.Http;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public sealed class CatalogServiceBundledTests
{
    [Fact]
    public void BundledM3uPath_IsUnderBaseDirectory()
    {
        var path = CatalogService.BundledM3uPath;
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data", "index.m3u"), path);
    }
}
