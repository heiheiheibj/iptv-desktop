using System.Net;
using System.Text;
using IptvDesktop.Models;
using IptvDesktop.Services;
using Xunit;

namespace IptvDesktop.Tests;

public sealed class EpgApiClientTests
{
    private sealed class Response
    {
        public string Channel { get; set; } = string.Empty;
        public int Total { get; set; }
    }

    private static EpgApiClient Create(StubHandler handler, AppSettings settings) =>
        new(new HttpClient(handler), () => true, () => settings);

    [Fact]
    public async Task EmptyKey_SendsNoRequest()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = Create(handler, new AppSettings { EpgApiKey = string.Empty });
        Assert.Null(await client.GetAsync<Response>("api/channels"));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task KeySent_401StopsFurtherRequests_UntilReset()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var settings = new AppSettings { EpgApiKey = "epg_read_plaintext_key" };
        var client = Create(handler, settings);
        Assert.Null(await client.GetAsync<Response>("api/channels"));
        Assert.Null(await client.GetAsync<Response>("api/channels"));
        Assert.Equal(1, handler.Calls);
        Assert.True(client.IsCircuitOpen);

        client.ResetAuthState();
        Assert.Null(await client.GetAsync<Response>("api/channels"));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task RetryAfter_StopsFurtherRequests()
    {
        var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "60");
            return response;
        });
        var settings = new AppSettings { EpgApiKey = SecretProtector.ProtectEpg("epg_read_protected_key") };
        var client = Create(handler, settings);
        Assert.Null(await client.GetAsync<Response>("api/channels"));
        Assert.Null(await client.GetAsync<Response>("api/channels"));
        Assert.Equal(1, handler.Calls);
        Assert.True(client.IsCircuitOpen);
    }

    [Fact]
    public async Task Success_DeserializesAndSendsKey()
    {
        string? sentKey = null;
        var handler = new StubHandler(request =>
        {
            sentKey = request.Headers.TryGetValues("X-API-Key", out var values) ? values.FirstOrDefault() : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"channel\":\"ABC\",\"total\":3}", Encoding.UTF8, "application/json")
            };
        });
        var settings = new AppSettings { EpgApiKey = "epg_read_legacy_plaintext" };
        var client = Create(handler, settings);
        var result = await client.GetAsync<Response>("api/channels");
        Assert.NotNull(result);
        Assert.Equal(3, result.Total);
        Assert.Equal("epg_read_legacy_plaintext", sentKey);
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
