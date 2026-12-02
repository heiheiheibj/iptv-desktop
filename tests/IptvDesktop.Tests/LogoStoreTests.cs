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
}
