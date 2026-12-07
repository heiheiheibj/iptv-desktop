using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IptvDesktop.Models;
using IptvDesktop.Services;
using Xunit;

namespace IptvDesktop.Tests;

public sealed class TimeShiftProbeServiceTests : IDisposable
{
    private readonly string _cacheFile = Path.Combine(Path.GetTempPath(), $"ts-test-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { if (File.Exists(_cacheFile)) File.Delete(_cacheFile); } catch { }
    }

    private (TimeShiftProbeService Probe, StubHandler Handler, TimeShiftCache Cache) Create(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        AppSettings? settings = null,
        bool allowLoopback = true)
    {
        var handler = new StubHandler(responder);
        var cache = new TimeShiftCache(_cacheFile);
        var probe = new TimeShiftProbeService(new HttpClient(handler), cache, settings ?? new AppSettings())
        {
            AllowLoopback = allowLoopback
        };
        return (probe, handler, cache);
    }

    private static Channel Channel(string url) => new()
    {
        Id = "test",
        Name = "test",
        Url = url
    };

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/vnd.apple.mpegurl") };

    private static string Live(int minutes) =>
        "#EXTM3U\n#EXT-X-VERSION:3\n" + string.Concat(Enumerable.Repeat("#EXTINF:60.000,\nseg.ts\n", minutes));

    [Fact]
    public void Constructor_WithoutInjectedHttpClient_DoesNotThrow()
    {
        var cache = new TimeShiftCache(_cacheFile);
        using var probe = new TimeShiftProbeService(null, cache, new AppSettings(), allowLoopback: true);
        Assert.NotNull(probe);
    }

    [Fact]
    public async Task PlainDynamicHlsWithLongWindow_IsUnknown()
    {
        var (probe, _, _) = Create(_ => Ok(Live(30)));
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/index.m3u8"));
        Assert.Equal(TimeShiftStatus.Unknown, result.Status);
        Assert.Equal(1800, result.Evidence.DeclaredWindowSeconds);
    }

    [Fact]
    public async Task DvrUrlHint_IsPossible()
    {
        var (probe, _, _) = Create(_ => Ok(Live(5)));
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/playlist_dvr.m3u8"));
        Assert.Equal(TimeShiftStatus.Possible, result.Status);
        Assert.True(result.Evidence.HasDvrUrlHint);
    }

    [Fact]
    public async Task EventPlaylist_IsNotYes()
    {
        var body = "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:EVENT\n" + Live(30);
        var (probe, _, _) = Create(_ => Ok(body));
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/event.m3u8"));
        Assert.NotEqual(TimeShiftStatus.Yes, result.Status);
        Assert.Contains("playlist-type-event", result.Evidence.Features);
    }

    [Fact]
    public async Task EndListWithoutPlaylistType_IsUnknown()
    {
        var body = "#EXTM3U\n#EXT-X-ENDLIST\n" + Live(30);
        var (probe, _, _) = Create(_ => Ok(body));
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/ended.m3u8"));
        Assert.Equal(TimeShiftStatus.Unknown, result.Status);
        Assert.Contains("ended-live", result.Evidence.Features);
    }

    [Fact]
    public async Task VodPlaylist_IsVod()
    {
        var body = "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-ENDLIST\n" + Live(30);
        var (probe, _, _) = Create(_ => Ok(body));
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/vod/index.m3u8"));
        Assert.Equal(TimeShiftStatus.Vod, result.Status);
    }

    [Fact]
    public async Task HistoryWithoutAbsoluteTime_StaysPossible()
    {
        var settings = new AppSettings
        {
            TimeShiftHistoryUrlTemplate = "https://cdn.example.com/history?start={start}&end={end}"
        };
        var (probe, _, _) = Create(request =>
            Ok(request.RequestUri!.Query.Contains("start=", StringComparison.Ordinal)
                ? Live(60)
                : Live(5)), settings);
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/index.m3u8?starttime=123"));
        Assert.Equal(TimeShiftStatus.Possible, result.Status);
        Assert.False(result.Evidence.HistoricalPlaylistConfirmed);
        Assert.Null(result.Evidence.VerifiedWindowSeconds);
    }

    [Fact]
    public async Task HistoryWithProgramDateTime_IsLimitedWithVerifiedWindow()
    {
        var settings = new AppSettings
        {
            TimeShiftHistoryUrlTemplate = "https://cdn.example.com/history?start={start}&end={end}"
        };
        var end = DateTimeOffset.UtcNow.AddMinutes(-10);
        var start = end.AddHours(-1);
        var history = "#EXTM3U\n"
                      + $"#EXT-X-PROGRAM-DATE-TIME:{start.AddMinutes(1):yyyy-MM-ddTHH:mm:ssZ}\n#EXTINF:60,\nold.ts\n"
                      + $"#EXT-X-PROGRAM-DATE-TIME:{end.AddMinutes(-1):yyyy-MM-ddTHH:mm:ssZ}\n#EXTINF:60,\nold2.ts\n";
        var (probe, _, _) = Create(request =>
            Ok(request.RequestUri!.Query.Contains("start=", StringComparison.Ordinal) ? history : Live(5)), settings);
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/index.m3u8?starttime=123"));
        Assert.Equal(TimeShiftStatus.Limited, result.Status);
        Assert.True(result.Evidence.HistoricalPlaylistConfirmed);
        Assert.NotNull(result.Evidence.VerifiedWindowSeconds);
    }

    [Fact]
    public async Task DashDynamicDepthWithoutSegmentCoverage_IsPossible()
    {
        const string mpd = "<MPD type=\"dynamic\" timeShiftBufferDepth=\"PT2H\"><Period id=\"p\"/></MPD>";
        var (probe, _, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mpd, Encoding.UTF8, "application/dash+xml")
        });
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/stream.mpd"));
        Assert.Equal(TimeShiftStatus.Possible, result.Status);
        Assert.Null(result.Evidence.VerifiedWindowSeconds);
        Assert.Equal(7200, result.Evidence.DeclaredWindowSeconds);
    }

    [Fact]
    public async Task DashWithSegmentTimeline_IsLimitedAndUnverified()
    {
        const string mpd = "<MPD type=\"dynamic\" timeShiftBufferDepth=\"PT2H\">"
                           + "<Period><AdaptationSet><SegmentTemplate><SegmentTimeline>"
                           + "<S t=\"0\" d=\"60\"/></SegmentTimeline></SegmentTemplate></AdaptationSet></Period></MPD>";
        var (probe, _, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mpd, Encoding.UTF8, "application/dash+xml")
        });
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/stream.mpd"));
        Assert.Equal(TimeShiftStatus.Limited, result.Status);
        Assert.Null(result.Evidence.VerifiedWindowSeconds);
    }

    [Fact]
    public async Task DashStatic_IsVodAndProtocolRecorded()
    {
        const string mpd = "<MPD type=\"static\"><Period/></MPD>";
        var (probe, _, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(mpd, Encoding.UTF8, "application/dash+xml")
        });
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/vod/stream.mpd"));
        Assert.Equal(TimeShiftStatus.Vod, result.Status);
        Assert.Equal("dash", result.Evidence.Protocol);
    }

    [Fact]
    public async Task VariantRelativeUri_UsesFinalResponseUri()
    {
        var seen = new ConcurrentBag<string>();
        var (probe, _, _) = Create(request =>
        {
            seen.Add(request.RequestUri!.ToString());
            return Ok(request.RequestUri.AbsolutePath.EndsWith("master.m3u8", StringComparison.Ordinal)
                ? "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000\n720p/index.m3u8\n"
                : Live(5));
        });
        await probe.ProbeAsync(Channel("https://cdn.example.com/master.m3u8"));
        Assert.Contains("https://cdn.example.com/720p/index.m3u8", seen);
    }

    [Fact]
    public async Task TruncatedManifest_CannotConfirmHistory()
    {
        var (probe, _, _) = Create(_ => Ok(Live(40) + new string('x', TimeShiftProbeService.MaxManifestBytes)));
        var result = await probe.ProbeAsync(Channel("https://cdn.example.com/live/index.m3u8?starttime=123"));
        Assert.True(result.Evidence.ManifestReadTruncated);
        Assert.False(result.Evidence.HistoricalPlaylistConfirmed);
        Assert.NotEqual(TimeShiftStatus.Limited, result.Status);
    }

    [Fact]
    public async Task SsrfLoopback_IsBlocked()
    {
        var (probe, handler, _) = Create(_ => Ok(Live(5)), allowLoopback: false);
        var result = await probe.ProbeAsync(Channel("http://127.0.0.1:8080/live.m3u8"));
        Assert.Equal(TimeShiftStatus.NotApplicable, result.Status);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SameUrlConcurrentProbes_OnlyOneRequest()
    {
        var (probe, handler, _) = Create(_ =>
        {
            Thread.Sleep(30);
            return Ok(Live(5));
        });
        var channel = Channel("https://cdn.example.com/live/shared.m3u8");
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => probe.ProbeAsync(channel)));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void CacheCorrupted_DiscardedAndRecovered()
    {
        File.WriteAllText(_cacheFile, "{not json");
        var cache = new TimeShiftCache(_cacheFile);
        Assert.Null(cache.TryGet("any-key"));
        cache.Put("any-key", TimeShiftProbeResult.FromEvidence(new TimeShiftEvidence(), TimeShiftStatus.Unknown));
        Assert.NotNull(cache.TryGet("any-key"));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int Calls { get; private set; }

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responder(request));
        }
    }
}
