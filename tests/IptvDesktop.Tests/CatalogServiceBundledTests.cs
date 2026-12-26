using System.Net.Http;
using IptvDesktop.Models;
using IptvDesktop.Services;
using Xunit.Abstractions;

namespace IptvDesktop.Tests;

public sealed class CatalogServiceBundledTests(ITestOutputHelper output)
{
    [Fact]
    public async Task BundledReset_OfflineReplacesCustomCatalogAndExportsEveryGroup()
    {
        var cached = new Catalog
        {
            Channels = [new() { IsCustomImported = true, Id = "custom", Url = "https://example.test/custom" }]
        };
        using var http = new HttpClient();
        Catalog? saved = null;
        var service = new CatalogService(http, () => false, () => cached, c => { saved = c; return true; });
        var catalog = await service.LoadAsync(CatalogService.DefaultSourceUrl, preferBundled: true);
        Assert.Same(catalog, saved);
        Assert.NotEmpty(catalog.Channels);
        Assert.DoesNotContain(catalog.Channels, c => c.IsCustomImported);
        Assert.Equal(catalog.Channels.Count, catalog.Summary.Total);

        var export = PlaylistExportService.BuildM3uLines(catalog.Channels);
        var restored = M3uParser.Parse(string.Join("\n", export)).Channels;
        Assert.Equal(catalog.Channels.Count, restored.Count);
        for (var i = 0; i < restored.Count; i++)
        {
            var before = catalog.Channels[i];
            Assert.Equal(before.Key, restored[i].Key);
            Assert.Equal(before.Url, restored[i].Url);
            Assert.Equal(before.Categories, restored[i].Categories);
            Assert.Equal(before.Headers, restored[i].Headers);
        }
        output.WriteLine($"Round trip: {restored.Count} channels, {restored.Count(c => c.Categories.Count > 1)} multi-group.");
    }

    [Fact]
    public void BundledM3uPath_IsUnderBaseDirectory()
    {
        var path = CatalogService.BundledM3uPath;
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data", "index.m3u"), path);
    }
}
