using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// A non-cloud model upstream's refusal that states a usage, credit or quota limit in its body is marked as rate limited
/// whatever its status (400, 402, 403, 429); an ordinary 400 or 403 (bad request, forbidden) and a body the gateway cannot
/// read (content-encoded) are not. A fake upstream in memory stands in for the model API.
/// </summary>
public sealed class GatewayUsageLimitBodyTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly GatewayLog _log;
    private GatewayHost? _host;

    public GatewayUsageLimitBodyTests() => _log = new GatewayLog(_db.ConnectionString);

    public ValueTask DisposeAsync()
    {
        _host?.Dispose();
        _db.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class Answer(int status, string body, string? encoding) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            if (encoding is not null) content.Headers.TryAddWithoutValidation("Content-Encoding", encoding);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = content });
        }
    }

    private sealed class ApiKeyCredentials : IGatewayCredentials
    {
        public (ClaudeMode Mode, string? Value) Claude() => (ClaudeMode.ApiKey, "sk-ant-FAKE-key-for-tests-0000");
        public string? XaiApiKey() => null;
        public GrokSession? GrokSession() => null;
        public Task<GrokRefreshResult> RefreshGrokAsync(bool force) => Task.FromResult(new GrokRefreshResult(false, false, "none", null));
    }

    private async Task<HttpStatusCode> CallAsync(int status, string body, string? encoding = null)
    {
        _host = new GatewayHost(new ApiKeyCredentials(), _log, new RunTokenRegistry(), new GatewayHostOptions
        {
            Listener = () => new InMemoryGatewayListener(),
            UpstreamHandler = new Answer(status, body, encoding),
            ConnectDialer = new FakeConnectDialer(),
        });
        await using var gateway = _host.Start(new RunGatewaySpec(7, "Alpha/agent1", GatewayFixture.AllModelVhosts, [], TimeSpan.FromHours(1))
            { RunKey = "run-7" }, new NoBus());
        using var client = ProxyClient.For(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://" + Vhosts.Model + "/v1/messages")
        {
            Content = new StringContent("""{"model":"fake","stream":false}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        using var response = await client.SendAsync(request, Ct);
        await response.Content.ReadAsStringAsync(Ct);
        return response.StatusCode;
    }

    private List<GatewayEvent> Limited() => _log.Read(7).Where(e => e.Kind == GatewayEventKinds.RateLimited).ToList();

    private const string CreditLow = """{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits."}}""";
    private const string Spending = """{"error":{"type":"billing_error","message":"You have reached your spending limit for this month."}}""";
    private const string Quota = """{"error":{"code":"insufficient_quota","message":"You exceeded your current quota, please check your plan and billing details."}}""";

    [Theory]
    [InlineData(400, CreditLow)]
    [InlineData(402, Spending)]
    [InlineData(403, Quota)]
    [InlineData(403, Spending)]
    public async Task ALimitInA400402Or403Body_IsMarkedRateLimited(int status, string body)
    {
        Assert.Equal((HttpStatusCode)status, await CallAsync(status, body));
        var marked = Assert.Single(Limited());
        Assert.Equal(status, marked.Status);
        Assert.Contains("kind=usage", marked.Detail);
    }

    [Theory]
    [InlineData(400, """{"type":"error","error":{"type":"invalid_request_error","message":"messages: text content blocks must be non-empty"}}""")]
    [InlineData(403, """{"error":{"type":"permission_error","message":"Forbidden: your key may not use this model."}}""")]
    [InlineData(400, "not json at all")]
    public async Task AnOrdinary400Or403_IsNotMarked(int status, string body)
    {
        Assert.Equal((HttpStatusCode)status, await CallAsync(status, body));
        Assert.Empty(Limited());
    }

    [Fact]
    public async Task A429_IsStillMarked()
    {
        await CallAsync(429, """{"type":"error","error":{"type":"rate_limit_error","message":"Number of requests has exceeded your rate limit."}}""");
        Assert.NotEmpty(Limited());
        Assert.All(Limited(), e => Assert.Equal(429, e.Status));
    }

    [Fact]
    public async Task AnEncodedBody_IsNotRead_SoNothingIsMarked()
    {
        await CallAsync(400, CreditLow, "gzip");
        Assert.Empty(Limited());
    }
}
