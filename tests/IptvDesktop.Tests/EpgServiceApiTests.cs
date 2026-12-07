using System.Net;
using System.Text;
using IptvDesktop.Models;
using IptvDesktop.Services;
using Xunit;

namespace IptvDesktop.Tests;

public sealed class EpgServiceApiTests
{
    private const string ApiJson =
        "{\"channel\":\"CCTV10.cn@SD\",\"date\":\"2026-12-07\",\"items\":[" +
        "{\"category\":\"教育\",\"description\":\"自然传奇\",\"end\":\"2026-12-07T01:26:00+08:00\"," +
        "\"source_id\":\"epg_pw_cn\",\"start\":\"2026-12-07T00:26:00+08:00\",\"title\":\"自然传奇-2026-360\"}]}";

    [Fact]
    public async Task GetProgramsFromApiAsync_ParsesItems()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Contains("channel=CCTV10.cn%40SD", request.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ApiJson, Encoding.UTF8, "application/json")
            };
        });
        var settings = new AppSettings
        {
            EpgApiBaseUrl = "https://iptvepg.8x86.com",
            EpgApiKey = "epg_read_plaintext_key",
            EpgApiEnabled = true
        };
        var client = new EpgApiClient(new HttpClient(handler), () => true, () => settings);
        var service = new EpgService(new HttpClient(), () => true, client);

        var programs = await service.GetProgramsFromApiAsync("CCTV10.cn@SD");

        Assert.Single(programs);
        Assert.Equal("自然传奇-2026-360", programs[0].Title);
        Assert.Equal("教育", programs[0].Category);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
