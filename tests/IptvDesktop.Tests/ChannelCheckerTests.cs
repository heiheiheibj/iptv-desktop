using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IptvDesktop.Models;
using IptvDesktop.Services;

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

        Assert.Equal(CheckStatus.Online, results["local"].Status);
        Assert.NotNull(results["local"].HttpCode);
        Assert.Contains(server.Requests, r => r.Contains("User-Agent: IPTV-TEST", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(server.Requests, r => r.Contains("Referer: http://example.test/", StringComparison.OrdinalIgnoreCase));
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
        Assert.True(reloaded.TryGetValue("persist_test", out var result));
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
        var otherId = Guid.NewGuid().ToString("N");
        var current = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase)
        {
            [otherId] = new CheckResult { Status = CheckStatus.Online, HttpCode = 200 }
        };

        var result = await checker.CheckOneAndSaveAsync(channel, 3000, current);
        var reloaded = new ChannelChecker(http, checkFile: _checkFile).LoadCached().Results;

        Assert.Equal(CheckStatus.Online, result.Status);
        Assert.Equal(CheckStatus.Online, reloaded[channel.Id].Status);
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
        Assert.Equal(CheckStatus.Online, reloaded[channel.Id].Status);
    }

    [Fact]
    public async Task CheckAsync_MarksInvalidUrl()
    {
        using var http = new HttpClient();
        var checker = new ChannelChecker(http, checkFile: _checkFile);
        var channel = new Channel { Id = "bad", Url = "ftp://example.test/live" };

        var results = await checker.CheckAsync(new[] { channel }, 2, 1000);

        Assert.Equal(CheckStatus.InvalidUrl, results["bad"].Status);
    }

    [Fact]
    public async Task CheckAsync_OfflineKeepsRemoteCacheAndMarksInvalidUrl()
    {
        using var http = new HttpClient();
        var checker = new ChannelChecker(http, () => false, _checkFile);
        var live = new ConcurrentDictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
        live["remote"] = new CheckResult { Status = CheckStatus.Online, HttpCode = 200 };
        var channels = new[]
        {
            new Channel { Id = "remote", Url = "https://example.test/live.m3u8" },
            new Channel { Id = "bad", Url = "ftp://example.test/live" }
        };

        var results = await checker.CheckAsync(channels, 2, 1000, live);

        Assert.Equal(CheckStatus.Online, results["remote"].Status);
        Assert.Equal(CheckStatus.InvalidUrl, results["bad"].Status);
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

        Assert.Equal(CheckStatus.Online, results["local_offline"].Status);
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

        Assert.Equal(CheckStatus.InvalidUrl, results["ssrf"].Status);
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

        Assert.Equal(CheckStatus.Online, results["bg"].Status);
        Assert.Equal(TimeShiftStatus.Unknown, results["bg"].TimeShiftStatus);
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

        Assert.Equal(CheckStatus.HttpError, results["broken-hls"].Status);
        Assert.Equal(404, results["broken-hls"].HttpCode);
        Assert.Contains("分片失效", results["broken-hls"].Error);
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

        Assert.Equal(CheckStatus.Online, results["good-hls"].Status);
        Assert.Equal(200, results["good-hls"].HttpCode);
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

        Assert.Equal(CheckStatus.InvalidUrl, results["ssrf-hls"].Status);
    }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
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
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class MiniServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();

        public ConcurrentBag<string> Requests { get; } = new();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public MiniServer()
        {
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

                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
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
