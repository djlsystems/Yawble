using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent's model calls through the run's gateway (yawble-agent.yawble.internal): the CLI posts &lt;base&gt;/chat/completions
/// with the run token (YAWBLE_AGENT_GATEWAY_TOKEN, its bearer; an api-key header is checked the same); the gateway checks it, forwards to the ONE upstream the model source names (the
/// Yawble Cloud model proxy of the linked site) with the agent token as Authorization: Bearer, streams the answer back and
/// files its usage. The placeholder is never replaced for any other host, a look-alike name or a path off the list; the
/// token is never in the gateway log or the usage rows. A fake proxy (in memory, no port) stands in for the site.
/// </summary>
public sealed class YawbleAgentGatewayTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Agent = "http://" + Vhosts.YawbleAgent;
    private const string CloudSite = "https://cloud.example.com/yawble/";
    private const string CloudToken = "yat_FAKE-agent-token-for-tests-0000";
    private const string Proxy = "https://cloud.example.com/yawble/api/agent/openai/v1";

    private readonly TempDb _db = new();
    private readonly CredentialService _credentials;
    private readonly YawbleAgentModel _model;
    private readonly RecordingUpstream _upstream = new();
    private readonly GatewayLog _log;
    private GatewayHost? _host;

    public YawbleAgentGatewayTests()
    {
        _credentials = CredentialService.FileFallback(Path.Combine(_db.Dir, "data"), _db.ConnectionString);
        _model = new YawbleAgentModel(_credentials);
        _log = new GatewayLog(_db.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
        await Task.CompletedTask;
        _db.Dispose();
    }

    /// <summary>Linked to <see cref="CloudSite"/> and signed in there.</summary>
    private void SignIn()
    {
        _model.CloudLink = () => YawbleCloudLink.From(CloudSite, "inst-42", null);
        _credentials.Set(CredentialSlot.YawbleCloudAgentToken, CloudToken);
        _credentials.Set(CredentialSlot.YawbleCloudAgentSite, CloudSite);
    }

    /// <summary>A fake Yawble Cloud model proxy: records every request it gets; accepts only the agent token as the bearer.</summary>
    private sealed class RecordingUpstream : HttpMessageHandler
    {
        public sealed record Seen(string Method, Uri Uri, string? ApiKey, string? Authorization, string Body);

        public ConcurrentQueue<Seen> Requests { get; } = new();

        public HttpStatusCode? Answer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? H(string name) => request.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Enqueue(new Seen(request.Method.Method, request.RequestUri!, H("api-key"), H("Authorization"), body));
            var status = Answer ?? (H("Authorization") == "Bearer " + CloudToken ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            if (status != HttpStatusCode.OK)
                return new HttpResponseMessage(status) { Content = new StringContent("""{"error":"signed_out","message":"signed out (fake)"}""", Encoding.UTF8, "application/json") };
            var sse = "data: {\"id\":\"c1\",\"model\":\"gpt-5.4-mini\",\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n"
                      + "data: {\"id\":\"c1\",\"model\":\"gpt-5.4-mini\",\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":7,"
                      + "\"prompt_tokens_details\":{\"cached_tokens\":3}}}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        }
    }

    /// <summary>Gateway credentials whose Yawble Agent model source answers what a test says (no store behind it).</summary>
    private sealed class SourceOnly(Func<AgentModelResolution> resolve) : IGatewayCredentials
    {
        public (ClaudeMode Mode, string? Value) Claude() => (ClaudeMode.Subscription, null);
        public string? XaiApiKey() => null;
        public GrokSession? GrokSession() => null;
        public Task<GrokRefreshResult> RefreshGrokAsync(bool force) => Task.FromResult(new GrokRefreshResult(false, false, "none", null));
        public AgentModelResolution YawbleAgentModel() => resolve();
    }

    private RunGateway Start(IGatewayCredentials? credentials = null, IReadOnlyList<string>? allowHosts = null)
    {
        _host = new GatewayHost(credentials ?? new GatewayCredentials(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")), null, yawbleAgent: _model),
            _log, new RunTokenRegistry(), new GatewayHostOptions
            {
                Listener = () => new InMemoryGatewayListener(),
                UpstreamHandler = _upstream,
                ConnectDialer = new FakeConnectDialer(),
            });
        return _host.Start(new RunGatewaySpec(7, "Alpha/agent1", RunGatewaySpec.VhostsFor("yawble-agent", default), allowHosts ?? [], TimeSpan.FromHours(1))
            { RunKey = "run-7" }, new NoBus());
    }

    private static HttpRequestMessage Chat(string url, string? apiKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent("""{"model":"gpt-5.4-mini","stream":true,"stream_options":{"include_usage":true},"messages":[]}""", Encoding.UTF8, "application/json"),
        };
        if (apiKey is not null) request.Headers.TryAddWithoutValidation("api-key", apiKey);
        return request;
    }

    private long UsageRows()
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM usage_events";
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>Every text the gateway wrote (its events and the usage rows), to look for the token in.</summary>
    private string Everything()
    {
        var sb = new StringBuilder();
        foreach (var e in _log.Read()) sb.Append(e).Append('\n');
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM usage_events";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            for (var i = 0; i < r.FieldCount; i++) sb.Append(r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
        return sb.ToString();
    }

    [Fact]
    public async Task AModelCall_GoesToTheYawbleCloudProxyOnly_WithTheBearer_AndItsUsageIsCounted()
    {
        SignIn();
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        using var response = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"content\":\"hi\"", body);
        var seen = Assert.Single(_upstream.Requests);
        Assert.Equal(new Uri(Proxy + "/chat/completions"), seen.Uri);
        Assert.Equal("POST", seen.Method);
        // The bearer replaces whatever the CLI sent; the run token (sent as api-key) never goes upstream.
        Assert.Equal("Bearer " + CloudToken, seen.Authorization);
        Assert.Null(seen.ApiKey);
        Assert.Contains("\"stream\":true", seen.Body);
        Assert.DoesNotContain(gateway.Token.Value, seen.Body + seen.Uri);

        // Counted like the other CLIs' model calls: one usage row for the run, from the stream's usage event (written once
        // the stream has ended, so waited for).
        await Wait.UntilAsync(() => UsageRows() == 1, "one usage row");
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_key, member, vhost, path, status, model, input_tokens, output_tokens, cache_read_tokens FROM usage_events";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(("run-7", "Alpha/agent1", Vhosts.YawbleAgent, "/chat/completions", 200L, "gpt-5.4-mini", 12L, 7L, 3L),
            (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8)));
        Assert.False(r.Read());
        Assert.DoesNotContain("yat_", Everything());
        Assert.DoesNotContain("yat_", body);
        Assert.True(GatewayLog.IsModelVhost(Vhosts.YawbleAgent));
    }

    [Theory]
    [InlineData("http://YAWBLE-AGENT.YAWBLE.INTERNAL/chat/completions")]
    [InlineData("http://Yawble-Agent.yawble.internal/chat/completions")]
    public async Task TheGatewaysHost_InAnyLetterCase_IsTheSameHost(string url)
    {
        SignIn();
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        using var response = await client.SendAsync(Chat(url, gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer " + CloudToken, Assert.Single(_upstream.Requests).Authorization);
    }

    [Theory]
    // The upstream itself named directly (plain http, as the sandbox's own client could): refused, never swapped.
    [InlineData("http://cloud.example.com/yawble/api/agent/openai/v1/chat/completions")]
    // Look-alikes of the gateway's host.
    [InlineData("http://evilyawble-agent.yawble.internal/chat/completions")]
    [InlineData("http://yawble-agent.yawble.internal.evil/chat/completions")]
    [InlineData("http://yawble-agent.yawble.internal.evil.com/chat/completions")]
    [InlineData("http://x.yawble-agent.yawble.internal/chat/completions")]
    [InlineData("http://yawble-agent-yawble.internal/chat/completions")]
    [InlineData("http://yawble-agent.yawble.internal./chat/completions")]
    // Another vendor's model host this run does not serve.
    [InlineData("http://model.yawble.internal/v1/messages")]
    [InlineData("http://xai.yawble.internal/v1/chat/completions")]
    public async Task ThePlaceholderSentToAnyOtherHost_IsNotReplaced_AndNothingLeaves(string url)
    {
        SignIn();
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        using var refused = await client.SendAsync(Chat(url, gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(_upstream.Requests);

        // The allowed call still goes through on the same gateway.
        using var allowed = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("Bearer " + CloudToken, Assert.Single(_upstream.Requests).Authorization);
    }

    [Fact]
    public async Task TheRunToken_AsItsGatewayTokenBearer_IsAccepted_AndReplacedUpstream()
    {
        // YAWBLE_AGENT_GATEWAY_TOKEN goes out as Authorization: Bearer <token>.
        SignIn();
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        var chat = Chat(Agent + "/chat/completions", null);
        chat.Headers.TryAddWithoutValidation("Authorization", "Bearer " + gateway.Token.Value);
        using var response = await client.SendAsync(chat, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seen = Assert.Single(_upstream.Requests);
        Assert.Equal("Bearer " + CloudToken, seen.Authorization);
        Assert.DoesNotContain(gateway.Token.Value, seen.Authorization + seen.ApiKey + seen.Body + seen.Uri);

        var wrong = Chat(Agent + "/chat/completions", null);
        wrong.Headers.TryAddWithoutValidation("Authorization", "Bearer not-the-run-token");
        using var refused = await client.SendAsync(wrong, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Single(_upstream.Requests);
    }

    [Fact]
    public async Task ACallStraightToTheGatewaysLoopbackAddress_IsNotItsModelHost_AndNothingLeaves()
    {
        // A client given http://127.0.0.1:<port> skips the proxy and sends origin-form with that Host: the gateway serves
        // the model only under its virtual host, so the run's URL stays http://yawble-agent.yawble.internal.
        SignIn();
        await using var gateway = Start();
        var host = $"127.0.0.1:{gateway.Port}";
        var request = $"POST /chat/completions HTTP/1.1\r\nHost: {host}\r\nAuthorization: Bearer {gateway.Token.Value}\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}";
        var (status, stream, conn) = await ProxyClient.RawAsync(gateway, request);
        using (conn) await stream.DisposeAsync();
        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(_upstream.Requests);
    }

    [Theory]
    [InlineData("yawble-agent.yawble.internal\u0000")]
    [InlineData("yawble-agent.yawble.internal\u0001")]
    [InlineData("yawble-agent.yawble.internal\u007f")]
    [InlineData("yawble-agent\u0000.yawble.internal")]
    [InlineData("yawble-agent.yawble.internal%00")]
    public async Task AHostWithANulOrControlCharacter_IsRefused_AndNothingLeaves(string host)
    {
        SignIn();
        await using var gateway = Start();
        var request = $"POST http://{host}/chat/completions HTTP/1.1\r\nHost: {host}\r\napi-key: {gateway.Token.Value}\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}";
        var (status, stream, conn) = await ProxyClient.RawAsync(gateway, request);
        using (conn) await stream.DisposeAsync();
        Assert.DoesNotContain(" 200 ", status);
        Assert.Matches(@"^HTTP/1\.1 4\d\d ", status);
        Assert.Empty(_upstream.Requests);

        using var client = ProxyClient.For(gateway);
        using var allowed = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task ACONNECTToTheUpstreamHost_IsRefused_SoThePlaceholderNeverReachesItByTunnel()
    {
        SignIn();
        await using var gateway = Start();
        var (status, stream, conn) = await ProxyClient.RawAsync(gateway,
            "CONNECT cloud.example.com:443 HTTP/1.1\r\nHost: cloud.example.com:443\r\n\r\n");
        using (conn) await stream.DisposeAsync();
        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(_upstream.Requests);
    }

    [Theory]
    [InlineData("GET", "/chat/completions")]
    [InlineData("POST", "/responses")]
    [InlineData("GET", "/models")]
    [InlineData("POST", "/v1/chat/completions")]
    [InlineData("POST", "/chat/completions/")]
    [InlineData("POST", "/chat/completions/../../deployments")]
    [InlineData("DELETE", "/chat/completions")]
    public async Task APathOrMethodOffTheList_IsRefused_AndTheAllowedCallPasses(string method, string path)
    {
        SignIn();
        await using var gateway = Start();
        var request = $"{method} {Agent}{path} HTTP/1.1\r\nHost: {Vhosts.YawbleAgent}\r\napi-key: {gateway.Token.Value}\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}";
        var (status, stream, conn) = await ProxyClient.RawAsync(gateway, request);
        using (conn) await stream.DisposeAsync();
        Assert.Matches(@"^HTTP/1\.1 (403|400) ", status);
        Assert.Empty(_upstream.Requests);

        using var client = ProxyClient.For(gateway);
        using var allowed = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Single(_upstream.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-the-run-token")]
    [InlineData(CloudToken)]
    public async Task AWrongOrMissingRunToken_Is401_AndNothingLeaves(string? presented)
    {
        SignIn();
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        using var refused = await client.SendAsync(Chat(Agent + "/chat/completions", presented), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Empty(_upstream.Requests);
        using var allowed = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task NotLinkedOrNotSignedIn_TheCallIsRefusedWithTheSentence_AndNothingLeaves()
    {
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        using (var response = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains("Link this computer to Yawble Cloud in Settings", await response.Content.ReadAsStringAsync(Ct));
        }
        _model.CloudLink = () => YawbleCloudLink.From(CloudSite, "inst-42", null);
        using (var response = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains("Sign in to Yawble Cloud in Settings", await response.Content.ReadAsStringAsync(Ct));
        }
        Assert.Empty(_upstream.Requests);
        Assert.Contains(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem && e.Detail == YawbleAgentModel.NotLinked);
        Assert.Contains(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem && e.Detail == YawbleAgentModel.CloudNotSignedIn);
    }

    [Fact]
    public async Task AGatewayWithNoModelSourceWired_RefusesWithoutAnOwnKeySentence()
    {
        await using var gateway = Start(new SourceOnly(() => AgentModelResolution.Refused(YawbleAgentModel.NoModelSource)));
        using var client = ProxyClient.For(gateway);
        using var response = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("key", text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_upstream.Requests);
    }

    [Fact]
    public async Task AnUpstreamThatIsNotHttps_IsNeverCalled()
    {
        // The link refuses http for model calls (CloudNotHttps); a source that named one anyway is refused at the gateway too.
        await using var gateway = Start(new SourceOnly(() =>
            new(new AgentModelUpstream(new Uri("http://cloud.example.com/yawble/api/agent/openai/v1"), "Authorization", "Bearer " + CloudToken, "bearer (Yawble Cloud)"), null)));
        using var client = ProxyClient.For(gateway);
        using var response = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("https", await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(_upstream.Requests);
        Assert.DoesNotContain("yat_", Everything());
    }

    [Fact]
    public async Task ASignInOrSignOut_ReachesTheNextCall_WithoutARestart()
    {
        await using var gateway = Start();
        using var client = ProxyClient.For(gateway);
        using (var first = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Empty(_upstream.Requests);
        SignIn();
        using (var second = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct))
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(new Uri(Proxy + "/chat/completions"), _upstream.Requests.Last().Uri);
        _model.CloudSignedOut();
        using (var third = await client.SendAsync(Chat(Agent + "/chat/completions", gateway.Token.Value), Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, third.StatusCode);
        Assert.Single(_upstream.Requests, r => r.Uri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal));
    }
}
