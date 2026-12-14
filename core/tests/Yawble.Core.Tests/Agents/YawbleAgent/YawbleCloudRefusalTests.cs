using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent's model calls to the Yawble Cloud model proxy (the source whose Kind is "bearer (Yawble Cloud)"): each
/// refusal of the proxy reaches the run as ONE sentence with the proxy's status, logged where the own key's refusals go,
/// and the model source is told (signed out, a refusal to note, a call that went through). The sign-in token is never in
/// a sentence, the log or a response. A fake proxy (in memory, no port, no live call) stands in for the cloud.
/// </summary>
public sealed class YawbleCloudRefusalTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "yat_FAKE0cloud0token0for0tests0000";
    private const string Bearer = "Bearer " + Token;
    private const string Site = "https://cloud-fake.yawble.test";
    private const string BaseUrl = Site + "/api/agent/openai/v1";
    private const string Agent = "http://" + Vhosts.YawbleAgent;
    private const string Model = "gpt-5.4-mini";

    /// <summary>A right-to-left override and a zero-width space (format characters a sentence must not carry).</summary>
    private static readonly string Rlo = ((char)0x202E).ToString();
    private static readonly string Zwsp = ((char)0x200B).ToString();

    private readonly TempDb _db = new();
    private readonly FakeCloud _cloud = new();
    private readonly GatewayLog _log;
    private GatewayHost? _host;

    public YawbleCloudRefusalTests() => _log = new GatewayLog(_db.ConnectionString);

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
        await Task.CompletedTask;
        _db.Dispose();
    }

    /// <summary>The fake proxy: answers what the test says; records the Authorization and api-key it was sent.</summary>
    private sealed class FakeCloud : HttpMessageHandler
    {
        public sealed record Seen(Uri Uri, string? Authorization, string? ApiKey, string Body);

        public ConcurrentQueue<Seen> Requests { get; } = new();

        public int Status { get; set; } = 200;
        public byte[] Body { get; set; } = [];
        public string ContentType { get; set; } = "application/json";
        public string? ContentEncoding { get; set; }
        public List<(string Name, string Value)> Headers { get; } = [];

        public void Json(int status, string json)
        {
            Status = status;
            Body = Encoding.UTF8.GetBytes(json);
            ContentType = "application/json";
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? H(string name) => request.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;
            Requests.Enqueue(new Seen(request.RequestUri!, H("Authorization"), H("api-key"),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            var content = new ByteArrayContent(Body);
            content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
            if (ContentEncoding is not null) content.Headers.TryAddWithoutValidation("Content-Encoding", ContentEncoding);
            var response = new HttpResponseMessage((HttpStatusCode)Status) { Content = content };
            foreach (var (name, value) in Headers) response.Headers.TryAddWithoutValidation(name, value);
            return response;
        }
    }

    /// <summary>Gateway credentials whose Yawble Agent source is the cloud's (or what a test gives); records what the gateway told it.</summary>
    private sealed class CloudSource(AgentModelUpstream upstream) : IGatewayCredentials
    {
        public int SignedOut;
        public int Ok;
        public ConcurrentQueue<(string Code, string Sentence)> Refused { get; } = new();

        public (ClaudeMode Mode, string? Value) Claude() => (ClaudeMode.Subscription, null);
        public string? XaiApiKey() => null;
        public GrokSession? GrokSession() => null;
        public Task<GrokRefreshResult> RefreshGrokAsync(bool force) => Task.FromResult(new GrokRefreshResult(false, false, "none", null));
        public AgentModelResolution YawbleAgentModel() => new(upstream, null);
        public void YawbleCloudSignedOut() => Interlocked.Increment(ref SignedOut);
        public void YawbleCloudRefused(string code, string sentence) => Refused.Enqueue((code, sentence));
        public void YawbleCloudCallOk() => Interlocked.Increment(ref Ok);
    }

    private static AgentModelUpstream CloudUpstream => new(new Uri(BaseUrl), "Authorization", Bearer, "bearer (Yawble Cloud)");

    private CloudSource _source = new(CloudUpstream);

    private RunGateway Start(AgentModelUpstream? upstream = null)
    {
        if (upstream is not null) _source = new CloudSource(upstream);
        _host = new GatewayHost(_source, _log, new RunTokenRegistry(), new GatewayHostOptions
        {
            Listener = () => new InMemoryGatewayListener(),
            UpstreamHandler = _cloud,
            ConnectDialer = new FakeConnectDialer(),
        });
        return _host.Start(new RunGatewaySpec(7, "Alpha/agent1", RunGatewaySpec.VhostsFor("yawble-agent", default), [], TimeSpan.FromHours(1))
            { RunKey = "run-7" }, new NoBus());
    }

    private static HttpRequestMessage Chat(string runToken, string model = Model, bool stream = true) =>
        new(HttpMethod.Post, Agent + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { model, stream, messages = Array.Empty<object>() }), Encoding.UTF8, "application/json"),
            Headers = { { "api-key", runToken } },
        };

    /// <summary>One call through a new gateway: the status, the body and the Retry-After the CLI got.</summary>
    private async Task<(HttpStatusCode Status, string Body, string? RetryAfter)> CallAsync(string model = Model, bool stream = true, AgentModelUpstream? upstream = null)
    {
        await using var gateway = Start(upstream);
        using var client = ProxyClient.For(gateway);
        using var response = await client.SendAsync(Chat(gateway.Token.Value, model, stream), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var retry = response.Headers.TryGetValues("Retry-After", out var v) ? string.Join(",", v) : null;
        return (response.StatusCode, body, retry);
    }

    /// <summary>The message the gateway's error JSON carries (what the CLI shows).</summary>
    private static string Sentence(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("error").GetProperty("message").GetString()!;
    }

    /// <summary>Every text the gateway wrote (its events and the usage rows).</summary>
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

    private void AssertNoToken(string response)
    {
        Assert.DoesNotContain("yat_", response);
        Assert.DoesNotContain("yat_", Everything());
        Assert.DoesNotContain("yat_", string.Concat(_source.Refused.Select(r => r.Code + r.Sentence)));
    }

    private static string Flat(string code, string message) => JsonSerializer.Serialize(new { error = code, message });

    private static string Nested(string code, string message) => JsonSerializer.Serialize(new { error = new { code, message, type = "invalid_request_error" } });

    [Fact]
    public async Task TheCall_GoesToTheCloudWithTheBearer_AndA2xxIsPassedOnUnchanged_AndCallOkIsTold()
    {
        const string sse = "data: {\"id\":\"c1\",\"model\":\"gpt-5.4-mini\",\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]\n\n";
        _cloud.Status = 200;
        _cloud.Body = Encoding.UTF8.GetBytes(sse);
        _cloud.ContentType = "text/event-stream";
        var (status, body, _) = await CallAsync();

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(sse, body);
        var seen = Assert.Single(_cloud.Requests);
        Assert.Equal(new Uri(BaseUrl + "/chat/completions"), seen.Uri);
        Assert.Equal(Bearer, seen.Authorization);
        Assert.Null(seen.ApiKey);
        Assert.Equal(1, _source.Ok);
        Assert.Equal(0, _source.SignedOut);
        Assert.Empty(_source.Refused);
        Assert.DoesNotContain(_log.Read(7), e => e.Kind is GatewayEventKinds.CredentialProblem or GatewayEventKinds.UpstreamError);
        // The forward line names the Kind only.
        Assert.Contains(_log.Read(7), e => e.Kind == GatewayEventKinds.Forward && e.Detail == "credential swapped: bearer (Yawble Cloud) <redacted>");
        AssertNoToken(body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedOut_SaysTheAccessIsAskedForAgain_TellsTheSourceToDropIt_AndIsACredentialProblem(bool nested)
    {
        _cloud.Json(401, nested ? Nested("signed_out", "You are signed out of Yawble Cloud; sign in again.") : Flat("signed_out", "You are signed out of Yawble Cloud; sign in again."));
        var (status, body, _) = await CallAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        // The site's own "sign in again" sentence is not shown for an access the link gives.
        Assert.Equal("Yawble Cloud no longer accepts yawble-agent's access on this computer; it was asked for again over the Cloud Link, so try again in a moment.", Sentence(body));
        Assert.DoesNotContain("sign in", Sentence(body), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, _source.SignedOut);
        Assert.Equal(0, _source.Ok);
        Assert.Empty(_source.Refused);
        var problem = Assert.Single(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem);
        Assert.Equal(Sentence(body), problem.Detail);
        // Not the own key's sentence.
        Assert.DoesNotContain(_log.Read(7), e => e.Detail?.Contains("refused your key", StringComparison.Ordinal) == true);
        var verdict = Yawble.Core.Launch.GatewayVerdicts.From(_log.Read(7));
        Assert.True(verdict.CredentialRejected);
        Assert.Equal(Sentence(body), verdict.Reason);
        AssertNoToken(body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"error":"unauthorized"}""")]
    [InlineData("""{"ERROR":{"CODE":"invalid_api_key","MESSAGE":"no"}}""")]
    public async Task A401WithoutTheSignedOutCode_IsSignedOutToo(string body401)
    {
        _cloud.Json(401, body401);
        var (status, body, _) = await CallAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.StartsWith("Yawble Cloud no longer accepts yawble-agent's access", Sentence(body));
        Assert.Equal(1, _source.SignedOut);
    }

    [Theory]
    [InlineData("balance_empty", 402, "your organization's Yawble Cloud credit is used up", "buy credits")]
    [InlineData("cap_reached", 402, "the Yawble Cloud spending cap is reached", "raise it")]
    [InlineData("usage_stopped", 403, "Yawble Cloud has stopped model usage", "billing page")]
    [InlineData("plan_not_allowed", 403, "your Yawble Cloud plan does not include Yawble Agent model calls", "upgrade the plan")]
    public async Task ACreditOrPlanRefusal_SaysWhichAndWhereToFixIt_AndTheSourceNotesIt(string code, int httpStatus, string which, string fix)
    {
        foreach (var nested in new[] { false, true })
        {
            _cloud.Json(httpStatus, nested ? Nested(code, "cloud's own words") : Flat(code, "cloud's own words"));
            _source = new CloudSource(CloudUpstream);
            var (status, body, retry) = await CallAsync();

            Assert.Equal(httpStatus, (int)status);
            var sentence = Sentence(body);
            Assert.Contains(which, sentence);
            Assert.Contains(fix, sentence);
            Assert.Contains("billing page at " + Site, sentence);
            Assert.Null(retry);
            var noted = Assert.Single(_source.Refused);
            Assert.Equal((code, sentence), noted);
            Assert.Equal(0, _source.SignedOut);
            Assert.Equal(0, _source.Ok);
            Assert.Contains(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem && e.Detail == sentence);
            AssertNoToken(body);
        }
    }

    /// <summary>
    /// The monthly usage limit (402 usage_limit) is the same sentence and the source notes it, but it is not a credential
    /// problem: the run's verdict is an untimed, account-wide limit a person resumes (no time, no Retry-After).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheMonthlyUsageLimit_IsAnUntimedHold_NotACredentialProblem(bool nested)
    {
        _cloud.Json(402, nested ? Nested("usage_limit", "cloud's own words " + Token) : Flat("usage_limit", "cloud's own words " + Token));
        var (status, body, retry) = await CallAsync();

        Assert.Equal(402, (int)status);
        var sentence = Sentence(body);
        Assert.Contains("this month's Yawble Cloud usage limit", sentence);
        Assert.Contains("add seats", sentence);
        Assert.Null(retry);
        Assert.Equal(("usage_limit", sentence), Assert.Single(_source.Refused));
        Assert.DoesNotContain(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem);
        var limited = Assert.Single(_log.Read(7), e => e.Kind == GatewayEventKinds.RateLimited);
        Assert.Equal("untimed kind=monthly", limited.Detail);
        var verdict = Yawble.Core.Launch.GatewayVerdicts.From(_log.Read(7));
        Assert.False(verdict.CredentialRejected);
        Assert.True(verdict.UsageUntimed);
        Assert.Null(verdict.RateLimitedUntil);
        Assert.False(verdict.RateLimitKnown);
        Assert.Equal(Yawble.Core.Launch.UsageLimitKinds.Monthly, verdict.RateLimitKind);
        AssertNoToken(body);
    }

    /// <summary>An ordinary cloud 429 is a timed rate limit that honors Retry-After (known); without one it is the first unknown wait.</summary>
    [Fact]
    public async Task ACloud429_HonorsRetryAfter_AsAKnownMemberRateLimit_AndWithoutOneIsUnknown()
    {
        _cloud.Json(429, Flat("rate_limited", "slow down"));
        _cloud.Headers.Add(("Retry-After", "40"));
        var before = DateTimeOffset.UtcNow;
        await CallAsync();
        var verdict = Yawble.Core.Launch.GatewayVerdicts.From(_log.Read(7));
        Assert.True(verdict.RateLimitKnown);
        Assert.Equal(Yawble.Core.Launch.UsageLimitKinds.Rate, verdict.RateLimitKind);
        Assert.False(verdict.UsageUntimed);
        Assert.InRange(verdict.RateLimitedUntil!.Value, before.AddSeconds(39), DateTimeOffset.UtcNow.AddSeconds(41));

        _cloud.Headers.Clear();
        await CallAsync();
        var unknown = Yawble.Core.Launch.GatewayVerdicts.From(_log.Read(7));
        Assert.False(unknown.RateLimitKnown);
        Assert.NotNull(unknown.RateLimitedUntil);
    }

    [Theory]
    [InlineData("Retry-After", "7", "try again in 7 s.", "7")]
    [InlineData("retry-after", "3", "try again in 3 s.", "3")]
    [InlineData("RETRY-AFTER", "0", "try again in 1 s.", "1")]
    [InlineData("Retry-After", "soon", "try again shortly.", null)]
    [InlineData("Retry-After", "-5", "try again shortly.", null)]
    [InlineData("Retry-After", "99999999999999", "try again shortly.", null)]
    [InlineData("Retry-After", "2000000000", "try again shortly.", null)]
    [InlineData(null, null, "try again shortly.", null)]
    public async Task RateLimited_SaysWhenToTryAgain_FromRetryAfter(string? header, string? value, string ending, string? passedOn)
    {
        _cloud.Json(429, Flat("rate_limited", "Too many model calls in a short time; try again in 7 seconds."));
        if (header is not null) _cloud.Headers.Add((header, value!));
        var (status, body, retry) = await CallAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.Equal("Yawble Cloud is rate-limiting model calls; " + ending, Sentence(body));
        Assert.Equal(passedOn, retry);
        Assert.Empty(_source.Refused);
        Assert.Equal(0, _source.SignedOut);
        // The run's verdict still knows it was rate-limited; not a credential problem.
        Assert.NotNull(Yawble.Core.Launch.GatewayVerdicts.From(_log.Read(7)).RateLimitedUntil);
        Assert.DoesNotContain(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem);
        AssertNoToken(body);
    }

    [Fact]
    public async Task RateLimited_RetryAfterAsADate_IsTurnedIntoSeconds()
    {
        _cloud.Json(429, Flat("rate_limited", "x"));
        _cloud.Headers.Add(("Retry-After", DateTimeOffset.UtcNow.AddSeconds(90).ToString("R")));
        var (_, body, retry) = await CallAsync();
        var s = int.Parse(retry!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(s, 80, 91);
        Assert.Equal($"Yawble Cloud is rate-limiting model calls; try again in {s} s.", Sentence(body));
    }

    [Fact]
    public async Task ModelUnknown_NamesTheModelAsSent_AndNothingElseOfTheRequest()
    {
        _cloud.Json(404, Flat("model_unknown", "The model \"gpt-9\" is not offered; the models list says which are."));
        var (status, body, _) = await CallAsync(model: "gpt-9");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("Yawble Cloud does not offer the model 'gpt-9' this run asked for: pick one of its models in Settings → Agents → Yawble Agent.", Sentence(body));
        Assert.Contains(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem && e.Detail == Sentence(body));
        Assert.DoesNotContain("messages", Sentence(body));
        Assert.Empty(_source.Refused);
    }

    [Fact]
    public async Task ModelRefused_NamesTheModel_CleanedAndCut()
    {
        _cloud.Json(400, Flat("model_refused", "The model service refused the request (context_length_exceeded); compact it."));
        var model = "gpt-5\u0000\u001b[31m-mini" + Rlo + new string('x', 500) + " " + Token;
        var (status, body, _) = await CallAsync(model: model);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var sentence = Sentence(body);
        Assert.StartsWith("Yawble Cloud's model service refused the request for the model 'gpt-5 [31m-mini", sentence);
        Assert.Contains("compact it and try again", sentence);
        Assert.DoesNotContain(sentence, c => char.IsControl(c) || c == Rlo[0]);
        Assert.True(sentence.Length < 250, sentence);
        // A refused request is not a setting to fix.
        Assert.DoesNotContain(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem);
        Assert.Contains(_log.Read(7), e => e.Kind == GatewayEventKinds.UpstreamError && e.Detail == sentence);
        AssertNoToken(body);
    }

    [Theory]
    [InlineData(502, "upstream_error", "The model service did not answer; try again in a moment.", "Yawble Cloud's model proxy answered 502: The model service did not answer; try again in a moment.")]
    [InlineData(400, "bad_request", "The request is not a chat completion request with a model.", "Yawble Cloud's model proxy answered 400: The request is not a chat completion request with a model.")]
    [InlineData(413, "bad_request", "The request body is larger than 16777216 bytes.", "Yawble Cloud's model proxy answered 413: The request body is larger than 16777216 bytes.")]
    [InlineData(503, "computer_offline", "This computer is offline.", "Yawble Cloud's model proxy answered 503: This computer is offline.")]
    public async Task AnyOtherCode_SaysWhatTheProxyAnswered_WithItsShortMessage(int httpStatus, string code, string message, string expected)
    {
        _cloud.Json(httpStatus, Nested(code, message));
        var (status, body, _) = await CallAsync();
        Assert.Equal(httpStatus, (int)status);
        Assert.Equal(expected, Sentence(body));
        Assert.Empty(_source.Refused);
        Assert.Equal(0, _source.SignedOut);
        Assert.DoesNotContain(_log.Read(7), e => e.Kind == GatewayEventKinds.CredentialProblem);
    }

    [Theory]
    [InlineData(500, "", "text/plain", "Yawble Cloud's model proxy answered 500.")]
    [InlineData(503, "Service Unavailable", "text/plain", "Yawble Cloud's model proxy answered 503: Service Unavailable")]
    [InlineData(502, "<html><body>Bad gateway</body></html>", "text/html", "Yawble Cloud's model proxy answered 502.")]
    [InlineData(500, "[1,2]", "application/json", "Yawble Cloud's model proxy answered 500.")]
    [InlineData(500, "{\"error\":", "application/json", "Yawble Cloud's model proxy answered 500.")]
    public async Task ANonJsonOrEmptyBody_SaysTheStatus_AndShortPlainTextOnly(int httpStatus, string raw, string type, string expected)
    {
        _cloud.Status = httpStatus;
        _cloud.Body = Encoding.UTF8.GetBytes(raw);
        _cloud.ContentType = type;
        var (status, body, _) = await CallAsync();
        Assert.Equal(httpStatus, (int)status);
        Assert.Equal(expected, Sentence(body));
    }

    [Fact]
    public async Task AHugeMessageWithControlCharacters_IsCleanedAndCut_AndATokenInItIsMasked()
    {
        var message = "line one\r\nline\ttwo \u0000\u0007\u001b[2J" + Zwsp + Rlo + "evil " + Token + " " + Bearer + " " + new string('m', 200_000);
        _cloud.Json(500, Flat("upstream_error_x", message));
        var (_, body, _) = await CallAsync();
        var sentence = Sentence(body);
        Assert.StartsWith("Yawble Cloud's model proxy answered 500: line one line two [2Jevil <redacted> <redacted> mmm", sentence);
        Assert.EndsWith("…", sentence);
        Assert.True(sentence.Length <= "Yawble Cloud's model proxy answered 500: ".Length + RunGateway.MaxCloudMessage + 1, sentence.Length.ToString());
        Assert.DoesNotContain(sentence, c => char.IsControl(c) || c == Zwsp[0] || c == Rlo[0]);
        AssertNoToken(body);
    }

    [Fact]
    public async Task ABodyOverTheReadCap_GivesTheStatusOnly()
    {
        _cloud.Json(500, Flat("upstream_error_x", new string('m', RunGateway.MaxCloudErrorBody + 10)));
        var (status, body, _) = await CallAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("Yawble Cloud's model proxy answered 500.", Sentence(body));
    }

    [Fact]
    public async Task AStreamedRequest_RefusedBeforeTheFirstByte_IsMappedTheSameWay()
    {
        _cloud.Json(402, Flat("balance_empty", "Your organization's yawble-agent balance is used up."));
        var (status, body, _) = await CallAsync(stream: true);
        Assert.Equal(HttpStatusCode.PaymentRequired, status);
        Assert.Contains("credit is used up", Sentence(body));
        Assert.Single(_source.Refused);
    }

    [Fact]
    public async Task AnErrorInsideA2xxStream_IsPassedOnUnchanged()
    {
        const string sse = "data: {\"id\":\"c1\",\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n"
                           + "data: {\"error\":{\"code\":\"upstream_error\",\"message\":\"stream broke\"}}\n\n";
        _cloud.Status = 200;
        _cloud.Body = Encoding.UTF8.GetBytes(sse);
        _cloud.ContentType = "text/event-stream";
        var (status, body, _) = await CallAsync(stream: true);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(sse, body);
        Assert.Empty(_source.Refused);
        Assert.Equal(1, _source.Ok);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(402)]
    public async Task AnyUpstreamYawbleAgentsSourceNames_IsTreatedAsTheCloudProxy_ThereIsNoOtherPath(int httpStatus)
    {
        // Whatever Kind the source gives, a refusal is the cloud's one sentence: no endpoint answer passes on raw.
        var raw = Flat("balance_empty", "the cloud's own words");
        _cloud.Json(httpStatus, raw);
        var other = new AgentModelUpstream(new Uri(BaseUrl), "Authorization", "Bearer yat_FAKE-agent-token-0000", "something else");
        var (status, body, _) = await CallAsync(upstream: other);
        Assert.Equal(httpStatus, (int)status);
        Assert.NotEqual(raw, body);
        Assert.Equal(httpStatus == 401 ? 1 : 0, _source.SignedOut);
        Assert.DoesNotContain(_log.Read(7), e => e.Detail is { } d && d.Contains("refused your key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("gzip", "the Yawble Cloud spending cap is reached")]
    [InlineData("zstd", "Yawble Cloud's model proxy answered 402.")]
    public async Task AnEncodedErrorBody_IsDecodedWhenItCanBe(string encoding, string expected)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(Flat("cap_reached", "x")));
        _cloud.Status = 402;
        _cloud.Body = ms.ToArray();
        _cloud.ContentEncoding = encoding;
        var (status, body, _) = await CallAsync();
        Assert.Equal(HttpStatusCode.PaymentRequired, status);
        Assert.Contains(expected, Sentence(body));
    }

    [Fact]
    public void TheMapping_NeverPutsTheTokenInASentence_WhateverTheCloudSends()
    {
        foreach (var code in new[] { "signed_out", "balance_empty", "cap_reached", "usage_limit", "usage_stopped", "plan_not_allowed", "rate_limited",
                     "model_refused", "model_unknown", "bad_request", "context_length_exceeded", "upstream_error", "computer_offline", "x" })
        foreach (var status in new[] { 400, 401, 402, 403, 404, 429, 500, 502, 503 })
        {
            var raw = Encoding.UTF8.GetBytes(Flat(code, "echo " + Bearer + " and " + Token.ToUpperInvariant().Replace("YAT_", "yat_")));
            var r = RunGateway.MapCloudRefusal(status, raw, null, 5, "model " + Token, Site, Bearer);
            Assert.DoesNotContain("yat_", r.Sentence);
            Assert.DoesNotContain(Token, r.Sentence);
            Assert.False(string.IsNullOrWhiteSpace(r.Sentence));
        }
    }
}
