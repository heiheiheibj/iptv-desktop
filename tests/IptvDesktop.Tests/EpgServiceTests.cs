using System.Net;
using System.Text;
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
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    var bytes = Encoding.UTF8.GetBytes(xml);
                    ctx.Response.ContentType = "application/xml; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        using var http = new HttpClient();
        var service = new EpgService(http, () => true);
        try
        {
            var (current, next) = await service.GetNowNextAsync($"http://127.0.0.1:{port}/epg.xml", "cctv1");
            Assert.NotNull(current);
            Assert.Equal("当前节目", current.Title);
            Assert.NotNull(next);
            Assert.Equal("下一节目", next.Title);
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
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

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
