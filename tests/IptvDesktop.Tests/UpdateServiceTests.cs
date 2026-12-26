using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class UpdateServiceTests
{
    [Theory]
    [InlineData("http://example.test/releases")]
    [InlineData("file:///C:/app.exe")]
    [InlineData("//example.test/release")]
    [InlineData("invalid")]
    [InlineData(null)]
    public void ReleasePage_RejectsNonHttpsAndFallsBackToOfficialPage(string? target)
    {
        Assert.Equal(UpdateService.ReleasesPageUrl, UpdateService.ResolveReleasePage(target));
        Assert.Equal("https", new Uri(UpdateService.ReleasesPageUrl).Scheme);
    }

    [Fact]
    public void ReleasePage_AcceptsHttps() =>
        Assert.Equal("https://example.test/releases/v1", UpdateService.ResolveReleasePage("HTTPS://example.test/releases/v1"));

    [Theory]
    [InlineData("v1.12.7", true, 1, 12, 7)]
    [InlineData("V1.12.6", true, 1, 12, 6)]
    [InlineData("1.13.0", true, 1, 13, 0)]
    [InlineData("v1.12.8-rc1", true, 1, 12, 8)]
    [InlineData("invalid", false, 0, 0, 0)]
    [InlineData("", false, 0, 0, 0)]
    public void TryParseTagVersion_ParsesExpectedVersions(string tag, bool expectedOk, int major, int minor, int build)
    {
        bool ok = UpdateService.TryParseTagVersion(tag, out var parsed);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.NotNull(parsed);
            Assert.Equal(new Version(major, minor, build), parsed);
        }
    }

    [Fact]
    public void ParseReleaseJson_PrefersSmallPatchZip_AndSelectsEditionFallback()
    {
        const string json = """
        {
          "tag_name": "v1.12.7",
          "html_url": "https://github.com/heiheiheibj/iptv-desktop/releases/tag/v1.12.7",
          "body": "1. 修复音画同步\n2. 新增增量更新",
          "assets": [
            {
              "name": "IptvDesktop-v1.12.7-Full-Subtitle-win-x64.zip",
              "size": 850000000,
              "browser_download_url": "https://example.com/full.zip"
            },
            {
              "name": "IptvDesktop-v1.12.7-Lite-win-x64.zip",
              "size": 210000000,
              "browser_download_url": "https://example.com/lite.zip"
            },
            {
              "name": "IptvDesktop-v1.12.7-Patch-win-x64.zip",
              "size": 52428800,
              "digest": "sha256:ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789",
              "browser_download_url": "https://example.com/patch.zip"
            }
          ]
        }
        """;

        var fullResult = UpdateService.ParseReleaseJson(json, new Version(1, 12, 6), isFullEdition: true);
        Assert.True(fullResult.HasUpdate);
        Assert.Equal("1.12.7", fullResult.LatestVersionText);
        Assert.NotNull(fullResult.PreferredAsset);
        Assert.Equal("IptvDesktop-v1.12.7-Patch-win-x64.zip", fullResult.PreferredAsset!.Name);
        Assert.True(fullResult.PreferredAsset.IsPatchPackage);
        Assert.Equal("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", fullResult.PreferredAsset.Sha256Hex);
        Assert.Equal("https://example.com/full.zip", fullResult.FullFallbackAsset?.DownloadUrl);

        var liteResult = UpdateService.ParseReleaseJson(json, new Version(1, 12, 6), isFullEdition: false);
        Assert.Equal("https://example.com/lite.zip", liteResult.FullFallbackAsset?.DownloadUrl);
    }

    [Fact]
    public void ParseReleaseJson_ReturnsNoUpdate_WhenAlreadyAtLatest()
    {
        const string json = """
        {
          "tag_name": "v1.12.6",
          "html_url": "https://github.com/heiheiheibj/iptv-desktop/releases/tag/v1.12.6",
          "body": "",
          "assets": []
        }
        """;

        var same = UpdateService.ParseReleaseJson(json, new Version(1, 12, 6), isFullEdition: false);
        Assert.False(same.HasUpdate);

        var newerLocal = UpdateService.ParseReleaseJson(json, new Version(1, 12, 7), isFullEdition: false);
        Assert.False(newerLocal.HasUpdate);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_FallsBackToWebRedirect_AndDisablesUnverifiedAutoPatchWhenApiRateLimited()
    {
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == UpdateService.LatestApiUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (url == UpdateService.LatestWebUrl)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/heiheiheibj/iptv-desktop/releases/tag/v1.12.7")
                };
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var result = await UpdateService.CheckForUpdatesAsync(
            httpClient: client,
            currentVersionOverride: new Version(1, 12, 6),
            isFullEditionOverride: true);

        Assert.True(result.HasUpdate);
        Assert.Equal("1.12.7", result.LatestVersionText);
        // 降级路径拿不到 SHA-256 摘要，必须禁用自动下载/执行。
        Assert.Null(result.PreferredAsset);
        Assert.Null(result.FullFallbackAsset);
        Assert.Contains("打开发布页", result.ReleaseNotes);
    }

    [Fact]
    public async Task DownloadAndPreparePatchAsync_VerifiesSha256AndExtractsExe()
    {
        var tempZip = Path.Combine(Path.GetTempPath(), $"iptv-test-patch-{Guid.NewGuid():N}.zip");
        string? extracted = null;
        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("IptvDesktop.exe");
                using var s = entry.Open();
                var payload = new byte[1200 * 1024];
                payload[0] = 0x4D;
                payload[1] = 0x5A;
                s.Write(payload, 0, payload.Length);
            }

            var zipBytes = await File.ReadAllBytesAsync(tempZip);
            var shaHex = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

            var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
                {
                    Headers = { ContentLength = zipBytes.Length }
                }
            });
            using var client = new HttpClient(handler);

            var asset = new UpdateAssetInfo(
                "IptvDesktop-v1.12.7-Patch-win-x64.zip",
                "https://example.com/patch.zip",
                zipBytes.Length,
                shaHex,
                IsPatchPackage: true);

            long reported = 0;
            var progress = new Progress<(long BytesRead, long? TotalBytes)>(p => reported = p.BytesRead);
            extracted = await UpdateService.DownloadAndPreparePatchAsync(asset, progress, client);

            Assert.True(File.Exists(Path.Combine(extracted, "IptvDesktop.exe")));
            Assert.Equal(zipBytes.Length, reported);

            // Corrupt digest must fail verification
            var badAsset = asset with { Sha256Hex = new string('0', 64) };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateService.DownloadAndPreparePatchAsync(badAsset, null, client));

            // Missing digest must fail before downloading/extracting
            var unsignedAsset = asset with { Sha256Hex = null };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpdateService.DownloadAndPreparePatchAsync(unsignedAsset, null, client));

            // Non-HTTPS download URL must be rejected
            var httpAsset = asset with { DownloadUrl = "http://example.com/patch.zip" };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpdateService.DownloadAndPreparePatchAsync(httpAsset, null, client));
        }
        finally
        {
            try { File.Delete(tempZip); } catch { }
            if (extracted is not null)
            {
                var root = Directory.GetParent(extracted)?.FullName;
                if (root is not null)
                    try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void BuildUpdaterScript_EscapesSingleQuotesAndTargetsPaths()
    {
        var script = UpdateService.BuildUpdaterScript(
            @"C:\Temp\it's\extracted",
            @"D:\iptv\publish\IPTV-完整翻译版",
            targetPid: 4242,
            tempRoot: @"C:\Temp\it's");

        Assert.Contains("$TargetPid = 4242", script);
        Assert.Contains(@"'C:\Temp\it''s\extracted'", script);
        Assert.Contains(@"'D:\iptv\publish\IPTV-完整翻译版'", script);
        Assert.Contains("Wait-Process -Id $TargetPid", script);
        Assert.Contains("Start-Process -FilePath $exe", script);
    }

    [Fact]
    public void BuildUpdaterScript_HasBalancedRollbackTryCatchAndRestoresFiles()
    {
        var script = UpdateService.BuildUpdaterScript(
            @"C:\Temp\extracted",
            @"D:\iptv\install",
            targetPid: 4242,
            tempRoot: @"C:\Temp\update");

        Assert.Contains("exit 0\r\n} catch", script);
        Assert.Contains("try {\r\ntry { Wait-Process", script);
        Assert.Contains("$backedUp += $rel", script);
        Assert.Contains("foreach ($rel in $backedUp)", script);
        Assert.Contains("Copy-Item -LiteralPath $backup -Destination $dst -Force", script);
        Assert.Contains("foreach ($rel in $created)", script);
        Assert.Contains("Remove-Item -LiteralPath $dst -Force", script);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
