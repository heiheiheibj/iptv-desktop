using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using IptvDesktop.Controllers;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.Tests.Subtitle;

namespace IptvDesktop.Tests;

public class ChannelCheckerTests : IDisposable
{
    // 每个测试用独立缓存文件，绝不写真实 checks.json（否则会清掉用户上次的测活结果）。
    private readonly string _checkFile = $"test-checks-{Guid.NewGuid():N}.json";

    public void Dispose()
    {
        var path = CacheStore.PathFor(_checkFile);
        if (File.Exists(path))
            File.Delete(path);
    }

    [Fact]
    public async Task ListScan_OnlyCountsTargetsAndPreservesFreshAndUnrelatedResults()
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var controller = new CheckController(checker, () => false, (_, _, _) => { });
        var cached = new Channel { Id = "cached", Url = "https://example.test/cached" };
        var stale = new Channel { Id = "stale", Url = "https://example.test/stale" };
        var missing = new Channel { Id = "missing", Url = "https://example.test/missing" };
        var start = DateTimeOffset.UtcNow;
        var keep = new CheckResult { Status = CheckStatus.Online, CheckedAtUtc = start.AddHours(-1) };
        controller.Results[cached.LineKey] = keep;
        controller.Results[stale.LineKey] = new() { Status = CheckStatus.Timeout, CheckedAtUtc = start.AddHours(-8) };
        var unrelated = new Channel { Url = "https://example.test/unrelated" };
        controller.Results[unrelated.LineKey] = new() { Status = CheckStatus.Online };
        Assert.True(controller.AreAllFresh([cached]));
        Assert.False(controller.AreAllFresh([stale]));
        Assert.False(controller.AreAllFresh([missing, cached]));

        Channel[] targets = [cached, stale];
        var result = await checker.CheckAsync(targets, 1, 1000, controller.Results, freshTtl: ChannelChecker.FreshTtl);
        Assert.Same(keep, result[cached.LineKey]);
        Assert.True(result[unrelated.LineKey].IsOnline);
        Assert.Equal(new CheckProgress(1, 2, 2), ChannelChecker.Summarize(targets, result, start));
        Assert.True(controller.AreAllFresh(targets));
    }

    [Fact]
    public async Task CheckAsync_SendsHeadersAndMarksOnline()
    {
        using var server = new MiniServer();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var checker = new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = true };
        var channel = new Channel
        {
            Id = "local",
            Name = "Local",
            Url = $"http://127.0.0.1:{server.Port}/live.m3u8",
            Headers = new Dictionary<string, string>
            {
                ["User-Agent"] = "IPTV-TEST",
                ["Referer"] = "http://example.test/"
            }
        };

        var results = await checker.CheckAsync(new[] { channel }, 4, 3000);

        Assert.Equal(CheckStatus.Online, results[channel.LineKey].Status);
        Assert.NotNull(results[channel.LineKey].HttpCode);
        Assert.Contains(server.Requests, r => r.Contains("User-Agent: IPTV-TEST", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(server.Requests, r => r.Contains("Referer: http://example.test/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CheckAsync_EmptyResponse_IsInvalidContent()
    {
        using var http = new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Array.Empty<byte>())
        }));
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "empty", Url = "https://cdn.example.com/live.aac" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.InvalidContent, results[channel.LineKey].Status);
        Assert.Contains("响应为空", results[channel.LineKey].Error);
    }

    [Fact]
    public async Task CheckAsync_HtmlResponse_IsInvalidContent()
    {
        using var http = new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<!doctype html><html><body>login</body></html>", Encoding.UTF8, "text/html")
        }));
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "html", Url = "https://cdn.example.com/live.aac" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.InvalidContent, results[channel.LineKey].Status);
        Assert.Contains("HTML", results[channel.LineKey].Error);
    }

    [Fact]
    public async Task CheckAsync_DirectAudioPayload_IsOnline()
    {
        using var http = new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0xFF, 0xF1, 0x50, 0x80 })
        }));
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "audio", Url = "https://cdn.example.com/live.aac" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.Online, results[channel.LineKey].Status);
    }

    [Fact]
    public async Task CheckAsync_TlsFailure_IsReportedAsTlsNetworkError()
    {
        Assert.Equal("TLS/证书握手失败", PlaybackHealthTracker.ClassifyLogMessage(
            "The SSL connection could not be established, see inner exception: Authentication failed"));
        using var http = new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new TlsFailingContent()
        }));
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "tls", Url = "https://cdn.example.com/live.aac" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.NetworkError, results[channel.LineKey].Status);
        Assert.Equal("TLS/证书握手失败", results[channel.LineKey].Error);
    }

    [Fact]
    public async Task CheckAsync_PersistsResultsForNextSession()
    {
        using var server = new MiniServer();
        var channel = new Channel
        {
            Id = "persist_test",
            Url = $"http://127.0.0.1:{server.Port}/live.m3u8"
        };

        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
        {
            await new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = true }
                .CheckAsync(new[] { channel }, 2, 3000);
        }

        using var http2 = new HttpClient();
        var reloaded = new ChannelChecker(http2, checkFile: _checkFile).LoadCached().Results;
        Assert.True(reloaded.TryGetValue(channel.LineKey, out var result));
        Assert.Equal(CheckStatus.Online, result!.Status);
        Assert.True(result.LatencyMs >= 0);
    }

    [Fact]
    public async Task CheckOneAndSaveAsync_UpdatesOnlyTargetAndPersists()
    {
        using var server = new MiniServer();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var checker = new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = true };
        var channel = new Channel
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = $"http://127.0.0.1:{server.Port}/live.m3u8"
        };
        var otherId = new Channel { Url = "https://example.test/other" }.LineKey;
        var current = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase)
        {
            [otherId] = new CheckResult { Status = CheckStatus.Online, HttpCode = 200 }
        };

        var result = await checker.CheckOneAndSaveAsync(channel, 3000, current);
        var reloaded = new ChannelChecker(http, checkFile: _checkFile).LoadCached().Results;

        Assert.Equal(CheckStatus.Online, result.Status);
        Assert.Equal(CheckStatus.Online, reloaded[channel.LineKey].Status);
        Assert.Equal(CheckStatus.Online, reloaded[otherId].Status); // 其它台沿用已有缓存
    }

    [Fact]
    public async Task CheckOneAndQueueSaveAsync_FlushesPendingSaveOnFlush()
    {
        using var server = new MiniServer();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var checker = new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = true };
        var channel = new Channel
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = $"http://127.0.0.1:{server.Port}/live.m3u8"
        };

        var result = await checker.CheckOneAndQueueSaveAsync(
            channel, 3000, new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase));
        checker.FlushPendingSave();

        var reloaded = new ChannelChecker(http, checkFile: _checkFile).LoadCached().Results;
        Assert.Equal(CheckStatus.Online, result.Status);
        Assert.Equal(CheckStatus.Online, reloaded[channel.LineKey].Status);
    }

    [Fact]
    public async Task CheckAsync_MarksInvalidUrl()
    {
        using var http = new HttpClient();
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "bad", Url = "ftp://example.test/live" };

        var results = await checker.CheckAsync(new[] { channel }, 2, 1000);

        Assert.Equal(CheckStatus.InvalidUrl, results[channel.LineKey].Status);
    }

    [Fact]
    public async Task CheckAsync_OfflineKeepsRemoteCacheAndMarksInvalidUrl()
    {
        using var http = new HttpClient();
        var checker = new ChannelChecker(http, () => false, _checkFile);
        var live = new ConcurrentDictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
        var channels = new[]
        {
            new Channel { Id = "remote", Url = "https://example.test/live.m3u8" },
            new Channel { Id = "bad", Url = "ftp://example.test/live" }
        };

        live[channels[0].LineKey] = new CheckResult { Status = CheckStatus.Online, HttpCode = 200 };
        var results = await checker.CheckAsync(channels, 2, 1000, live);

        Assert.Equal(CheckStatus.Online, results[channels[0].LineKey].Status);
        Assert.Equal(CheckStatus.InvalidUrl, results[channels[1].LineKey].Status);
    }

    [Fact]
    public async Task CheckAsync_OfflineStillChecksLoopbackTargets()
    {
        using var server = new MiniServer();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var checker = new ChannelChecker(http, () => false, _checkFile) { AllowLoopback = true };
        var channel = new Channel
        {
            Id = "local_offline",
            Url = $"http://127.0.0.1:{server.Port}/live.m3u8"
        };

        var results = await checker.CheckAsync(new[] { channel }, 2, 3000);

        Assert.Equal(CheckStatus.Online, results[channel.LineKey].Status);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/live.m3u8")]
    [InlineData("http://localhost:8080/live.m3u8")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]:8080/live.m3u8")]
    [InlineData("http://0.0.0.0:8080/live.m3u8")]
    public async Task CheckAsync_BlocksLoopbackAndLinkLocalSsrfTargetsByDefault(string url)
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "ssrf", Url = url };

        var results = await checker.CheckAsync(new[] { channel }, 1, 1000);

        Assert.Equal(CheckStatus.InvalidUrl, results[channel.LineKey].Status);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CheckAsync_WithoutTimeShift_IsNotBlockedBySlowProbe()
    {
        using var probeHttp = new HttpClient(new SlowProbeHandler());
        var cacheFile = Path.Combine(Path.GetTempPath(), $"ts-bg-{Guid.NewGuid():N}.json");
        var cache = new TimeShiftCache(cacheFile);
        var settings = new AppSettings();
        using var probe = new TimeShiftProbeService(probeHttp, cache, settings) { AllowLoopback = true };
        using var http = new HttpClient(new CountingHandler());
        var checker = new ChannelChecker(http, checkFile: _checkFile, timeShiftProbe: probe) { AllowLoopback = true };
        var channel = new Channel { Id = "bg", Name = "bg", Url = "https://cdn.example.com/live.m3u8" };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var results = await checker.CheckAsync(new[] { channel }, 1, 1000, includeTimeShift: false);
        sw.Stop();

        Assert.Equal(CheckStatus.Online, results[channel.LineKey].Status);
        Assert.Equal(TimeShiftStatus.Unknown, results[channel.LineKey].TimeShiftStatus);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"测活被时移探测阻塞：{sw.ElapsedMilliseconds}ms");
        try { File.Delete(cacheFile); } catch { }
    }

    [Fact]
    public async Task CheckAsync_M3u8With404Segment_MarksHttpErrorInsteadOfFalseOnline()
    {
        var handler = new RouteHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("live.m3u8", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6.0,\nseg0.ts\n")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var checker = new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = true };
        var channel = new Channel { Id = "broken-hls", Url = "https://cdn.example.com/live/live.m3u8" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.HttpError, results[channel.LineKey].Status);
        Assert.Equal(404, results[channel.LineKey].HttpCode);
        Assert.Contains("分片失效", results[channel.LineKey].Error);
    }

    [Fact]
    public async Task CheckAsync_MasterM3u8WithValidVariantAndSegment_MarksOnline()
    {
        var handler = new RouteHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/master.m3u8")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000000\nhd/index.m3u8\n")
                };
            }
            if (path == "/hd/index.m3u8")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXTINF:4.0,\nseg1.ts\n")
                };
            }
            if (path == "/hd/seg1.ts")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 })
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var checker = new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = true };
        var channel = new Channel { Id = "good-hls", Url = "https://cdn.example.com/master.m3u8" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.Online, results[channel.LineKey].Status);
        Assert.Equal(200, results[channel.LineKey].HttpCode);
    }

    [Fact]
    public async Task CheckAsync_M3u8PointingToLoopbackSegment_BlockedBySsrfGuard()
    {
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("#EXTM3U\n#EXTINF:4.0,\nhttp://127.0.0.1:8080/internal.ts\n")
        });
        using var http = new HttpClient(handler);
        var checker = new ChannelChecker(http, checkFile: _checkFile) { AllowLoopback = false };
        var channel = new Channel { Id = "ssrf-hls", Url = "https://cdn.example.com/live.m3u8" };

        var results = await checker.CheckAsync(new[] { channel }, 1, 3000);

        Assert.Equal(CheckStatus.InvalidUrl, results[channel.LineKey].Status);
    }

    [Theory]
    [InlineData("<html>login</html>", "text/html")]
    [InlineData("{\"error\":\"denied\"}", "application/json")]
    [InlineData("", "video/mp2t")]
    public async Task HlsSegmentReturningAnErrorPageOrEmptyBody_IsNotOnline(string body, string type)
    {
        using var http = new HttpClient(new RouteHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = req.RequestUri!.AbsolutePath == "/live"
                ? new StringContent("#EXTM3U\n#EXTINF:4,\nseg.ts\n")
                : new StringContent(body, Encoding.UTF8, type)
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Id = "bad-segment", Url = "https://cdn.example.com/live" };
        var result = (await checker.CheckAsync([ch], 1, 3000))[ch.LineKey];
        Assert.Equal(CheckStatus.InvalidContent, result.Status);
        Assert.Contains("分片", result.Error);
    }

    [Fact]
    public async Task HlsSegmentRefusingRange_RetriesWithoutRange()
    {
        var calls = new List<bool>();
        using var http = new HttpClient(new RouteHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/live.m3u8")
                return new(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXTINF:4,\nseg.ts\n") };
            calls.Add(req.Headers.Range != null);
            return req.Headers.Range != null
                ? new(HttpStatusCode.RequestedRangeNotSatisfiable)
                : new(HttpStatusCode.OK) { Content = new ByteArrayContent([0x47, 0x40, 0, 0x10]) };
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Id = "range", Url = "https://cdn.example.com/live.m3u8" };
        Assert.True((await checker.CheckAsync([ch], 1, 3000))[ch.LineKey].IsOnline);
        Assert.Equal(new[] { true, false }, calls);
    }

    [Fact]
    public async Task SegmentTlsFailure_WithLocalizedMessage_IsReportedAsTls()
    {
        using var http = new HttpClient(new RouteHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/live.m3u8" => new(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=123\nhd.m3u8\n") },
            "/hd.m3u8" => new(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXTINF:4,\nseg.ts\n") },
            _ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "安全连接失败")
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Id = "tls", Url = "https://cdn.example.com/live.m3u8" };
        var result = (await checker.CheckAsync([ch], 1, 3000))[ch.LineKey];
        Assert.Equal(CheckStatus.NetworkError, result.Status);
        Assert.Equal("TLS/证书握手失败", result.Error);
    }

    [Fact]
    public async Task ReloadDuringScan_RetainsSharedLineAndDropsRemovedInFlightLineOnDiskAndInUi()
    {
        var retained = new Channel { Url = "https://example.test/a" };
        var removed = new Channel { Url = "https://example.test/b" };
        CheckController controller = null!;
        using var http = new HttpClient(new RouteHandler(_ =>
        {
            controller.PruneToCatalog([retained], persist: false);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xF1, 0x50, 0x80]) };
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        controller = new CheckController(checker, () => false, (_, _, _) => { });
        await controller.StartScanAsync(new Catalog { Channels = [removed, retained] }, 1, 2000,
            true, true, (_, _, _) => { }, () => Task.CompletedTask, () => { });
        Assert.False(controller.IsScanning);
        Assert.True(controller.TryGetResult(retained)?.IsOnline);
        Assert.Null(controller.TryGetResult(removed));
        Assert.Equal(retained.LineKey, Assert.Single(checker.LoadCached().Results).Key);
    }

    [Fact]
    public async Task InFlightCheck_DoesNotOverwriteMoreRecentPlaybackFailure()
    {
        var ch = new Channel { Id = "racing", Url = "https://cdn.example.com/live" };
        var live = new ConcurrentDictionary<string, CheckResult>();
        using var http = new HttpClient(new RouteHandler(_ =>
        {
            live[ch.LineKey] = new CheckResult { Status = CheckStatus.NetworkError, Error = "TLS/证书握手失败" };
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xff, 0xf1, 0, 0]) };
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var result = (await checker.CheckAsync([ch], 1, 3000, live))[ch.LineKey];
        Assert.Equal(CheckStatus.NetworkError, result.Status);
        Assert.Equal(result.Error, checker.LoadCached().Results[ch.LineKey].Error);
    }

    [Theory]
    [InlineData("audio/mpeg", "Access denied")]
    [InlineData("video/mp2t", "{\"error\":\"blocked\"}")]
    [InlineData("application/octet-stream", "暂时无法播放，请稍后再试")]
    [InlineData("application/vnd.apple.mpegurl", "Service unavailable")]
    public async Task MediaTypeAlone_DoesNotMakeTextPlayable(string type, string body)
    {
        using var http = new HttpClient(new RouteHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, type)
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Url = "https://radio.example.test/live" };
        Assert.Equal(CheckStatus.InvalidContent, (await checker.CheckAsync([ch], 1, 2000))[ch.LineKey].Status);
    }

    [Theory]
    [InlineData("/live", 1)]
    [InlineData("/live.m3u8", 9)]
    [InlineData("/live", 41)]
    public async Task FragmentedHls_ReadsCompleteFirstUriAndChecksTheSegment(string path, int chunkSize)
    {
        var requested = new List<string>();
        using var http = new HttpClient(new RouteHandler(req =>
        {
            var target = req.RequestUri!.PathAndQuery;
            requested.Add(target);
            if (target == "/hd/first.ts?part=1")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([0x47, 0x40, 0, 0x10]) };
            var body = target == path
                ? "\uFEFF#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=123\nhd/index.m3u8\n"
                : target == "/hd/index.m3u8" ? "#EXTM3U\n#EXTINF:4,\nfirst.ts?part=1\n" : null;
            return body is null ? new(HttpStatusCode.NotFound)
                : new(HttpStatusCode.OK) { Content = new StreamContent(new ShortReads(Encoding.UTF8.GetBytes(body), chunkSize)) };
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Url = "https://radio.example.test" + path };
        var result = (await checker.CheckAsync([ch], 1, 2000))[ch.LineKey];
        Assert.Equal(new[] { path, "/hd/index.m3u8", "/hd/first.ts?part=1" }, requested);
        Assert.True(result.IsOnline);
    }

    [Fact]
    public async Task HiddenPlaylist_PartialRangeCannotTruncateTheSegmentAddress()
    {
        var body = "#EXTM3U\n#" + new string('x', 1000) + "\n#EXTINF:4,\nsegment.ts?part=2\n";
        var paths = new List<string>();
        using var http = new HttpClient(new RouteHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            paths.Add(path);
            if (path != "/radio")
                return path == "/segment.ts?part=2"
                    ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xF1, 0x50, 0x80]) }
                    : new(HttpStatusCode.NotFound);
            if (req.Headers.Range is null)
                return new(HttpStatusCode.OK) { Content = new StringContent(body) };
            var partial = new StringContent(body[..1024]);
            partial.Headers.ContentRange = new(0, 1023, body.Length);
            return new(HttpStatusCode.PartialContent) { Content = partial };
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Url = "https://example.test/radio" };
        var result = (await checker.CheckAsync([ch], 1, 2000))[ch.LineKey];
        Assert.Equal("/segment.ts?part=2", paths.Last());
        Assert.True(result.IsOnline);
    }

    [Fact]
    public async Task LiveAudio_DoesNotWaitForAnotherBlock()
    {
        using var http = new HttpClient(new RouteHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new LiveAudio())
        }));
        var checker = new ChannelChecker(http, () => true, _checkFile);
        var ch = new Channel { Url = "https://example.test/radio" };
        Assert.True((await checker.CheckAsync([ch], 1, 1000))[ch.LineKey].IsOnline);
    }

    private sealed class ShortReads(byte[] body, int chunkSize) : MemoryStream(body)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
    }

    private sealed class LiveAudio() : MemoryStream([0xff, 0xf1, 0x50, 0x80, 0, 0, 0, 0])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == 0 ? base.ReadAsync(buffer[..4], cancellationToken) : throw new IOException("广播仍在等待后续数据");
    }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class TlsFailingContent : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromException<Stream>(new HttpRequestException(
                "The SSL connection could not be established, see inner exception: Authentication failed"));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new HttpRequestException(
                "The SSL connection could not be established, see inner exception: Authentication failed"));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class SlowProbeHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(3000, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXTINF:60,\nseg.ts\n")
            };
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0xFF, 0xF1, 0x50, 0x80 })
            });
        }
    }

    [Fact]
    public async Task LocalHttps_UntrustedCertificateIsRejectedByRealHttpClient()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        async Task ServeAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(limit.Token);
            await using var tls = new SslStream(client.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, limit.Token);
            }
            catch (AuthenticationException) { } // 客户端拒绝临时自签证书。
            catch (IOException) { }
        }
        var server = ServeAsync();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var checker = new ChannelChecker(http, () => true, _checkFile) { AllowLoopback = true };
        var ch = new Channel { Url = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/live" };
        var result = (await checker.CheckAsync([ch], 1, 8000, cancellationToken: limit.Token))[ch.LineKey];
        await server;
        Assert.Equal(CheckStatus.NetworkError, result.Status);
        Assert.Equal("TLS/证书握手失败", result.Error);
        Assert.False(checker.LoadCached().Results[ch.LineKey].IsOnline);
    }

    [IntegrationFact(audio: true)]
    [Trait("Category", "Integration")]
    public async Task LocalRadio_ProbeAndVlcUseSameHeadersAndManualPauseIsNotAFault()
    {
        using var wave = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(wave, new NAudio.Wave.WaveFormat(16000, 16, 1)))
            writer.Write(new byte[32000 * 12], 0, 32000 * 12);
        using var server = new MiniServer(wave.ToArray());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var checker = new ChannelChecker(http, () => true, _checkFile) { AllowLoopback = true };
        var channel = new Channel
        {
            Url = $"http://127.0.0.1:{server.Port}/radio.wav", Name = "Local Radio",
            Headers = { ["user-agent"] = "IPTV-Test-Radio", ["referer"] = "https://example.test/" }
        };
        Assert.True((await checker.CheckAsync([channel], 1, 3000))[channel.LineKey].IsOnline);
        var probeRequests = server.Requests.Count;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = "创建播放控件";
        var thread = new Thread(() =>
        {
            try
            {
                using var view = new LibVLCSharp.WinForms.VideoView();
                view.CreateControl();
                using var player = new PlayerService(view, new Config.SubtitleOptions(), 500);
                var faults = new ConcurrentQueue<string>();
                int starts = 0;
                player.StatusChanged += (_, status) => { if (status.IsFault) faults.Enqueue(status.Message); };
                player.PlaybackStarted += (_, _) => Interlocked.Increment(ref starts);
                void PumpUntil(Func<bool> ready, int milliseconds)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (!ready() && watch.ElapsedMilliseconds < milliseconds)
                    {
                        System.Windows.Forms.Application.DoEvents();
                        Thread.Sleep(15);
                    }
                    Assert.True(ready(), stage + " " + string.Join(" / ", faults));
                }
                stage = "初始化 VLC";
                var init = player.InitializeAsync();
                PumpUntil(() => init.IsCompleted, 45000);
                Assert.True(init.GetAwaiter().GetResult());
                stage = "播放";
                player.Mute = true;
                var play = player.PlayAsync(channel);
                PumpUntil(() => play.IsCompleted && Volatile.Read(ref starts) == 1, 8000);
                play.GetAwaiter().GetResult();
                stage = "暂停";
                player.SetPaused(true);
                var paused = System.Diagnostics.Stopwatch.StartNew();
                PumpUntil(() => paused.ElapsedMilliseconds >= 1300, 2500);
                stage = "恢复";
                player.SetPaused(false);
                PumpUntil(() => paused.ElapsedMilliseconds >= 1650, 1000);
                stage = "检查播放事件与请求头";
                Assert.Empty(faults);
                Assert.Equal(1, starts);
                Assert.True(server.Requests.Count > probeRequests);
                Assert.All(server.Requests, headers =>
                {
                    Assert.Contains("User-Agent: IPTV-Test-Radio", headers, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("Referer: https://example.test/", headers, StringComparison.OrdinalIgnoreCase);
                });
                stage = "释放播放器";
            }
            catch (Exception ex) { done.TrySetException(ex); return; }
            done.TrySetResult();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(60)); }
        catch (TimeoutException) { throw new TimeoutException($"电台实播超时，阶段为{stage}。"); }
    }

    private sealed class MiniServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();

        public ConcurrentBag<string> Requests { get; } = new();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private readonly byte[]? _wave;

        public MiniServer(byte[]? wave = null)
        {
            _wave = wave;
            _listener.Start();
            _ = RunAsync();
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }

        private async Task RunAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = HandleAsync(client);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    var lines = new List<string>();
                    while (await reader.ReadLineAsync() is { Length: > 0 } line)
                        lines.Add(line);
                    Requests.Add(string.Join("\r\n", lines));

                    var requestLine = lines.FirstOrDefault() ?? string.Empty;
                    var path = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? string.Empty;
                    var isPlaylist = path.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                    var body = isPlaylist
                        ? Encoding.ASCII.GetBytes("#EXTM3U\n#EXTINF:2,\nsegment.ts\n")
                        : _wave ?? new byte[] { 0x47, 0x40, 0x00, 0x10 };
                    var contentType = isPlaylist
                        ? "application/vnd.apple.mpegurl"
                        : _wave is null ? "audio/aac" : "audio/wav";
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    var response = new byte[header.Length + body.Length];
                    Buffer.BlockCopy(header, 0, response, 0, header.Length);
                    Buffer.BlockCopy(body, 0, response, header.Length, body.Length);
                    await stream.WriteAsync(response);
                }
            }
            catch
            {
                // 测试服务器忽略连接中断。
            }
        }
    }
}
