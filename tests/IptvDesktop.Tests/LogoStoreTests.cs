using System.Drawing;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class LogoStoreTests
{
    [Fact]
    public void SaveAndLoad_RoundTripsFromDiskCache()
    {
        const string base64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==";
        var bytes = Convert.FromBase64String(base64);
        var url = $"https://example.test/logo-{Guid.NewGuid():N}.png";

        LogoStore.Save(url, bytes);
        var image = LogoStore.Load(url);

        Assert.NotNull(image);
        Assert.Equal(1, image!.Width);
        Assert.Equal(1, image.Height);
    }

    [Fact]
    public void Save_IgnoresInvalidImagePayload()
    {
        var htmlBytes = "<html><body>404 Not Found</body></html>"u8.ToArray();
        var url = $"https://example.test/not-an-image-{Guid.NewGuid():N}.png";

        LogoStore.Save(url, htmlBytes);

        Assert.False(LogoStore.Exists(url));
        Assert.Null(LogoStore.LoadThumbnail(url, 48));
    }

    [Fact]
    public void Load_FallsBackToSeedDirectoryAndCopiesBackToCache()
    {
        const string base64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==";
        var bytes = Convert.FromBase64String(base64);
        var url = $"https://example.test/seeded-{Guid.NewGuid():N}.png";

        var cachePath = LogoStore.PathFor(url);
        if (File.Exists(cachePath))
            File.Delete(cachePath);

        var seedDir = Path.Combine(AppContext.BaseDirectory, "logos-seed");
        Directory.CreateDirectory(seedDir);
        var seedPath = Path.Combine(seedDir, Path.GetFileName(cachePath));
        File.WriteAllBytes(seedPath, bytes);
        LogoStore.RefreshSeedNames();
        try
        {
            // 种子命中即视为已存在（CacheAllAsync 据此跳过下载）。
            Assert.True(LogoStore.Exists(url));
            Assert.False(File.Exists(cachePath));

            using var image = LogoStore.Load(url);
            Assert.NotNull(image);
            Assert.True(File.Exists(cachePath)); // 命中种子后拷回用户缓存
        }
        finally
        {
            if (File.Exists(seedPath))
                File.Delete(seedPath);
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
    }
}
