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
