using System.Net;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public sealed class EpgServiceTests
{
    [Fact]
    public async Task GetNowNextAsync_ReturnsCurrentAndNextProgram()
    {
        var now = DateTimeOffset.UtcNow;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <tv>
              <channel id="cctv1"><display-name>CCTV-1</display-name></channel>
              <programme start="{now.AddHours(-1):yyyyMMddHHmmss} +0000" stop="{now.AddHours(1):yyyyMMddHHmmss} +0000" channel="cctv1">
                <title lang="zh">当前节目</title><desc>当前节目描述</desc>
              </programme>
              <programme start="{now.AddHours(1):yyyyMMddHHmmss} +0000" stop="{now.AddHours(2):yyyyMMddHHmmss} +0000" channel="cctv1">
                <title lang="zh">下一节目</title>
              </programme>
            </tv>
            """;
        using var http = new HttpClient(new XmlHandler(Task.FromResult(xml)));
        var service = new EpgService(http, () => true);
        var (current, next) = await service.GetNowNextAsync("https://example.test/epg.xml", "cctv1");
        Assert.NotNull(current);
        Assert.Equal("当前节目", current.Title);
        Assert.NotNull(next);
        Assert.Equal("下一节目", next.Title);
    }

    [Fact]
    public async Task GetNowNextAsync_DoesNotShowEndedProgramAsNext()
    {
        var now = DateTimeOffset.UtcNow;
        var xml = $"""
            <tv><programme channel="a" start="{now.AddHours(-2):yyyyMMddHHmmss} +0000"
                stop="{now.AddHours(-1):yyyyMMddHHmmss} +0000"><title>已结束</title></programme></tv>
            """;
        using var http = new HttpClient(new XmlHandler(Task.FromResult(xml)));
        var service = new EpgService(http, () => true);
        var (current, next) = await service.GetNowNextAsync("https://example.test/epg.xml", "a");
        Assert.Null(current);
        Assert.Null(next);
    }

    [Fact]
    public async Task GetProgramsAsync_CancellingOneViewerKeepsSharedDownloadForOthers()
    {
        var xml = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new XmlHandler(xml.Task);
        using var http = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        var service = new EpgService(http, () => true);
        const string url = "https://example.test/epg.xml";
        var first = service.GetProgramsAsync(url, "a", cts.Token);
        var second = service.GetProgramsAsync(url, "b");
        cts.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            xml.SetResult("""<tv><programme channel="b" start="20261201100000 +0800"><title>新闻</title></programme></tv>""");
        }
        Assert.Equal("新闻", Assert.Single(await second).Title);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GetNowNextAsync_NoUrlReturnsNull()
    {
        using var http = new HttpClient();
        var service = new EpgService(http, () => true);
        var (current, next) = await service.GetNowNextAsync(null, "cctv1");
        Assert.Null(current);
        Assert.Null(next);
    }

    private sealed class XmlHandler(Task<string> xml) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(await xml.WaitAsync(token)) };
        }
    }
}
