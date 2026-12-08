using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent's Yawble Cloud model source: the device-flow sign-in the core runs against the linked site (a fake cloud in
/// memory: no port, no live call), the agent token kept in the credential store for that site only, the bearer upstream the
/// gateway gets, the cloud's sign-out and refusals as the status shows them, setMode's refusals, sign-out, and the screens'
/// fake. The token is never in the status, a log line or an error. Fake tokens only.
/// </summary>
public sealed class YawbleCloudSignInTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "yat_FAKE-agent-token-for-tests-0000";
    private const string Site = "https://cloud.example.com/";
    private const string ComputerId = "inst-42";

    private readonly TempDb _db = new();
    private readonly CredentialService _credentials;
    private readonly FakeCloud _cloud = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
    private readonly ConcurrentQueue<TimeSpan> _waits = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly YawbleAgentModel _model;

    public YawbleCloudSignInTests()
    {
        _credentials = CredentialService.FileFallback(Path.Combine(_db.Dir, "data"), _db.ConnectionString);
        _model = new YawbleAgentModel(_credentials, cloudHandler: _cloud, clock: _clock, delay: (d, ct) =>
        {
            _waits.Enqueue(d);
            _clock.Advance(d);
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, log: _log.Enqueue)
        {
            CloudLink = () => YawbleCloudLink.From(Site, ComputerId, "desk-1"),
        };
    }

    public void Dispose() => _db.Dispose();

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// The cloud's agent sign-in routes as the site answers them: start gives a device code; each token poll takes the next
    /// scripted answer (the last one repeats). Records every request.
    /// </summary>
    private sealed class FakeCloud : HttpMessageHandler
    {
        public sealed record Seen(string Method, Uri Uri, string? Authorization, string Body);

        public ConcurrentQueue<Seen> Requests { get; } = new();
        public Queue<(int Status, string Body)> TokenAnswers { get; } = new();
        public (int Status, string Body) StartAnswer { get; set; } = (200, """
            {"deviceCode":"dev-code-1","userCode":"BCDF-GHJK","verificationUri":"https://cloud.example.com/agent/link",
             "verificationUriComplete":"https://cloud.example.com/agent/link?code=BCDF-GHJK","interval":5,"expiresIn":600}
            """);
        public Func<HttpRequestMessage, Task>? Before { get; set; }
        public bool Unreachable { get; set; }

        /// <summary>What the model proxy (/api/agent/openai/v1/...) answers a run's call.</summary>
        public (int Status, string Body) ProxyAnswer { get; set; } = (200, """{"id":"c1","choices":[]}""");

        public IEnumerable<Seen> Polls => Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/api/agent/device/token", StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Enqueue(new Seen(request.Method.Method, request.RequestUri!,
                request.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : null, body));
            if (Before is { } before) await before(request);
            if (Unreachable) throw new HttpRequestException("No such host is known. (fake)");
            var path = request.RequestUri!.AbsolutePath;
            (int Status, string Body) answer = path.EndsWith("/api/agent/device/start", StringComparison.Ordinal) ? StartAnswer
                : path.EndsWith("/api/agent/device/token", StringComparison.Ordinal) ? (TokenAnswers.Count > 1 ? TokenAnswers.Dequeue() : TokenAnswers.Peek())
                : path.EndsWith("/api/agent/signout", StringComparison.Ordinal) ? (204, "")
                : path.Contains("/api/agent/openai/v1/", StringComparison.Ordinal) ? ProxyAnswer
                : (404, "");
            return new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") };
        }
    }

    private static (int, string) Error(int status, string code) => (status, $$"""{"error":"{{code}}","message":"fake {{code}}"}""");

    private static (int, string) Approved(string? token) =>
        (200, new JsonObject { ["token"] = token, ["person"] = new JsonObject { ["id"] = "p1" }, ["org"] = new JsonObject { ["id"] = "o1" } }.ToJsonString());

    private ModelCredentials Screens() => new(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")).EnsureCreated(), yawbleAgent: _model);

    private YawbleCloudAgentStatus Cloud() => Screens().Status().YawbleAgent!.Cloud;

    private string StatusJson() => JsonSerializer.Serialize(Screens().Status(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private async Task SignInAsync(params (int, string)[] answers)
    {
        foreach (var a in answers) _cloud.TokenAnswers.Enqueue(a);
        await Screens().StartYawbleCloudSignInAsync(Ct);
        await _model.CloudSignIn.Polling;
    }

    /// <summary>Everything a person or a log could read: the status JSON, the log lines, the database files.</summary>
    private string Readable()
    {
        var sb = new StringBuilder(StatusJson()).Append('\n').AppendJoin('\n', _log);
        var store = Path.Combine(_db.Dir, "data", "credentials");
        foreach (var file in Directory.EnumerateFiles(_db.Dir, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(store, StringComparison.Ordinal)))
        {
            using var read = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            sb.Append(new StreamReader(read).ReadToEnd());
        }
        return sb.ToString();
    }

    [Fact]
    public async Task TheDeviceFlow_PendingThenSlowDownThenApproved_KeepsTheTokenForTheSite_AndNeverShowsIt()
    {
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", null, null, null, "cloud.example.com"), Cloud());
        var gate = new TaskCompletionSource();
        var polled = 0;
        _cloud.Before = async r =>
        {
            // The status while the person has not approved yet: signingIn with the code and the page, no token.
            if (r.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal) && ++polled == 1) await gate.Task;
        };
        _cloud.TokenAnswers.Enqueue(Error(428, "authorization_pending"));
        _cloud.TokenAnswers.Enqueue(Error(429, "slow_down"));
        _cloud.TokenAnswers.Enqueue(Error(428, "authorization_pending"));
        _cloud.TokenAnswers.Enqueue(Approved(Token));

        var start = await Screens().StartYawbleCloudSignInAsync(Ct);
        Assert.Equal("BCDF-GHJK", start.UserCode);
        Assert.Equal("https://cloud.example.com/agent/link?code=BCDF-GHJK", start.VerificationUrl);
        // Ten minutes from the start; the clock itself has moved on by now, as the background polling waited on it.
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 12, 10, 0, TimeSpan.Zero), start.ExpiresAt);
        var json = JsonSerializer.Serialize(start, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.StartsWith("{\"userCode\":\"BCDF-GHJK\",\"verificationUrl\":\"https://cloud.example.com/agent/link?code=BCDF-GHJK\",\"expiresAt\":", json);

        await Wait.UntilAsync(() => polled == 1, "the first poll");
        Assert.Equal(new YawbleCloudAgentStatus("signingIn", null, "BCDF-GHJK", "https://cloud.example.com/agent/link?code=BCDF-GHJK", "cloud.example.com"), Cloud());
        gate.SetResult();
        await _model.CloudSignIn.Polling;

        // The start named this computer as the Cloud Link knows it.
        var started = Assert.Single(_cloud.Requests, r => r.Uri.AbsolutePath == "/api/agent/device/start");
        Assert.Equal(new Uri("https://cloud.example.com/api/agent/device/start"), started.Uri);
        var body = JsonNode.Parse(started.Body)!;
        Assert.Equal((ComputerId, "desk-1"), (body["computerId"]!.GetValue<string>(), body["computerName"]!.GetValue<string>()));
        Assert.All(_cloud.Polls, p => Assert.Equal("dev-code-1", JsonNode.Parse(p.Body)!["deviceCode"]!.GetValue<string>()));
        Assert.Equal(4, _cloud.Polls.Count());
        // The interval the site gave, and five seconds more after slow_down.
        Assert.Equal([5, 5, 10, 10], _waits.Select(w => w.TotalSeconds));

        Assert.Equal(Token, _credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Equal(Site, _credentials.Get(CredentialSlot.YawbleCloudAgentSite));
        Assert.Equal(new YawbleCloudAgentStatus("signedIn", null, null, null, "cloud.example.com"), Cloud());
        Assert.True(_model.CloudSignedIn);
        // Signing in does not switch the source: the person chooses it.
        Assert.Equal(YawbleAgentModel.OwnKey, _model.Mode);
        Assert.DoesNotContain("yat_", Readable());
    }

    [Theory]
    [InlineData(403, "access_denied", YawbleCloudSignIn.Denied)]
    [InlineData(400, "expired_token", YawbleCloudSignIn.Expired)]
    [InlineData(404, "not_found", "Yawble Cloud refused the sign-in (404): sign in again")]
    public async Task ADeniedOrExpiredSignIn_EndsWithItsSentence_AndKeepsNothing(int status, string code, string sentence)
    {
        await SignInAsync(Error(428, "authorization_pending"), Error(status, code));
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", sentence, null, null, "cloud.example.com"), Cloud());
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Equal(2, _cloud.Polls.Count());
    }

    [Fact]
    public async Task ACodeNobodyApproves_ExpiresOnTheClock_AndPollingStops()
    {
        _cloud.StartAnswer = (200, """{"deviceCode":"dev-code-1","userCode":"BCDF-GHJK","verificationUri":"https://cloud.example.com/agent/link","interval":5,"expiresIn":12}""");
        await SignInAsync(Error(428, "authorization_pending"));
        Assert.Equal(YawbleCloudSignIn.Expired, Cloud().Message);
        Assert.Equal(2, _cloud.Polls.Count()); // at 5 s and 10 s; at 15 s the code had expired
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
    }

    [Fact]
    public async Task AnUnreachableSite_DuringPolling_IsAskedAgain_UntilItAnswers()
    {
        var failures = 2;
        _cloud.Before = r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal) && failures-- > 0) throw new HttpRequestException("fake reset");
            return Task.CompletedTask;
        };
        await SignInAsync(Approved(Token));
        Assert.Equal("signedIn", Cloud().State);
        Assert.Equal(3, _cloud.Polls.Count());
    }

    [Fact]
    public async Task Cancel_StopsPolling_AndATokenThatComesLaterIsNotKept()
    {
        var waiting = new TaskCompletionSource();
        var model = new YawbleAgentModel(_credentials, cloudHandler: _cloud, clock: _clock, delay: async (d, ct) =>
        {
            waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        })
        {
            CloudLink = () => YawbleCloudLink.From(Site, ComputerId, null),
        };
        _cloud.TokenAnswers.Enqueue(Approved(Token));
        var screens = new ModelCredentials(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")).EnsureCreated(), yawbleAgent: model);
        await screens.StartYawbleCloudSignInAsync(Ct);
        await waiting.Task;
        Assert.Equal("signingIn", screens.Status().YawbleAgent!.Cloud.State);
        var polling = model.CloudSignIn.Polling;
        screens.CancelYawbleCloudSignIn();
        await polling;
        Assert.Empty(_cloud.Polls);
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", null, null, null, "cloud.example.com"), screens.Status().YawbleAgent!.Cloud);
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        // A computer with no name sends none.
        Assert.Null(JsonNode.Parse(_cloud.Requests.First().Body)!["computerName"]);
    }

    [Fact]
    public async Task ALinkThatChangesDuringTheSignIn_KeepsNoToken()
    {
        var site = Site;
        _model.CloudLink = () => YawbleCloudLink.From(site, ComputerId, null);
        _cloud.Before = r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)) site = "https://other.example.com/";
            return Task.CompletedTask;
        };
        await SignInAsync(Approved(Token));
        Assert.Equal(YawbleCloudSignIn.LinkChanged, Cloud().Message);
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
    }

    [Theory]
    [InlineData(" yat_FAKE-agent-token-0000 ")]
    [InlineData("yat_FAKE-agent-token-0000 ")]
    [InlineData("yat_FAKE-agent-token-0000\n")]
    [InlineData("yat_FAKE agent-token-0000")]
    [InlineData("")]
    [InlineData("yat_")]
    [InlineData("FAKE-agent-token-without-prefix")]
    [InlineData("YAT_FAKE-agent-token-0000")]
    [InlineData("yat_FAKE-agent-token-é")]
    [InlineData(null)]
    public async Task ATokenAnswerThatIsNotAPlainAgentToken_IsRefused_NotStored(string? token)
    {
        await SignInAsync(Approved(token));
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", YawbleCloudSignIn.BadToken, null, null, "cloud.example.com"), Cloud());
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentSite));
    }

    [Fact]
    public async Task ATokenAtTheLengthLimit_IsKept_AndOneLongerIsRefused()
    {
        Assert.True(YawbleCloudTokenShape.IsUsable("yat_" + new string('a', 196)));
        Assert.False(YawbleCloudTokenShape.IsUsable("yat_" + new string('a', 197)));
        await SignInAsync(Approved("yat_" + new string('a', 197)));
        Assert.Equal(YawbleCloudSignIn.BadToken, Cloud().Message);
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        _cloud.TokenAnswers.Clear();
        await SignInAsync(Approved("yat_" + new string('a', 196)));
        Assert.Equal("signedIn", Cloud().State);
    }

    [Theory]
    [InlineData("https://cloud.example.com", "https://cloud.example.com/")]
    [InlineData("https://cloud.example.com/", "https://cloud.example.com/")]
    [InlineData("https://Cloud.EXAMPLE.com/yawble", "https://cloud.example.com/yawble/")]
    [InlineData("https://cloud.example.com/yawble/", "https://cloud.example.com/yawble/")]
    [InlineData("https://cloud.example.com/yawble/?x=1#y", "https://cloud.example.com/yawble/")]
    public async Task TheLinkSite_WithOrWithoutATrailingSlashOrAPath_GivesTheRoutesUnderIt(string site, string root)
    {
        _model.CloudLink = () => YawbleCloudLink.From(site, ComputerId, null);
        await SignInAsync(Approved(Token));
        Assert.Equal(new Uri(root + "api/agent/device/start"), _cloud.Requests.First().Uri);
        Assert.Equal(new Uri(root + "api/agent/device/token"), _cloud.Polls.Single().Uri);
        Assert.Equal(root, _credentials.Get(CredentialSlot.YawbleCloudAgentSite));

        var up = _model.Resolve(YawbleAgentModel.YawbleCloud).Upstream!;
        Assert.Equal(new Uri(root + "api/agent/openai/v1"), up.BaseUrl);
        Assert.Equal(new Uri(root + "api/agent/openai/v1/chat/completions"), up.Target("/chat/completions"));
        Assert.Equal(new Uri(root + "api/agent/openai/v1/models"), up.Target("/models"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ftp://cloud.example.com/")]
    [InlineData("http://cloud.example.com/")]
    [InlineData("https://user:pw@cloud.example.com/")]
    [InlineData("not a url")]
    public void ALinkThatIsMissingOrNotHttps_IsNotALink(string? site)
    {
        Assert.Null(YawbleCloudLink.From(site, ComputerId, null));
        Assert.Null(YawbleCloudLink.From(Site, " ", null));
        Assert.NotNull(YawbleCloudLink.From("http://127.0.0.1:5000/", ComputerId, null));
    }

    [Fact]
    public async Task Resolve_GivesTheBearerUpstreamWithTheToken_OnlyForTheSiteThatGaveIt()
    {
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.Resolve(YawbleAgentModel.YawbleCloud).Problem);
        await SignInAsync(Approved(Token));
        var up = _model.Resolve(YawbleAgentModel.YawbleCloud).Upstream!;
        Assert.Equal((new Uri("https://cloud.example.com/api/agent/openai/v1"), "Authorization", "Bearer " + Token, "bearer (Yawble Cloud)"),
            (up.BaseUrl, up.Header, up.Value, up.Kind));
        Assert.DoesNotContain(Token, up.ToString());

        // Linked to another site now: the token is never sent there.
        _model.CloudLink = () => YawbleCloudLink.From("https://evil.example.com/", ComputerId, null);
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.Resolve(YawbleAgentModel.YawbleCloud).Problem);
        Assert.Equal("notSignedIn", Cloud().State);
        // Not linked at all.
        _model.CloudLink = () => null;
        Assert.Equal(YawbleAgentModel.NotLinked, _model.Resolve(YawbleAgentModel.YawbleCloud).Problem);
        Assert.Equal(new YawbleCloudAgentStatus("notLinked", null, null, null, null), Cloud());
        // A link that cannot be read is not linked.
        _model.CloudLink = () => throw new InvalidOperationException("fake");
        Assert.Equal(YawbleAgentModel.NotLinked, _model.Resolve(YawbleAgentModel.YawbleCloud).Problem);
        // A local http site: linked, but no model call goes there.
        _model.CloudLink = () => YawbleCloudLink.From("http://127.0.0.1:5000/", ComputerId, null);
        _credentials.Set(CredentialSlot.YawbleCloudAgentSite, "http://127.0.0.1:5000/");
        Assert.Equal(YawbleAgentModel.CloudNotHttps, _model.Resolve(YawbleAgentModel.YawbleCloud).Problem);
    }

    [Fact]
    public async Task SetMode_RefusesWithAPlainReason_UntilLinkedAndSignedIn()
    {
        var screens = Screens();
        _model.CloudLink = () => null;
        var refusal = Assert.Throws<BusRefusal>(() => screens.SetMode("yawble-agent", "yawbleCloud"));
        Assert.Equal(("not_linked", "link this computer to Yawble Cloud first"), (refusal.Code, refusal.Message));
        Assert.Equal("not_linked", (await Assert.ThrowsAsync<BusRefusal>(() => screens.StartYawbleCloudSignInAsync(Ct))).Code);
        Assert.Empty(_cloud.Requests);

        _model.CloudLink = () => YawbleCloudLink.From(Site, ComputerId, null);
        refusal = Assert.Throws<BusRefusal>(() => screens.SetMode("yawble-agent", "yawbleCloud"));
        Assert.Equal(("not_signed_in", "sign in to Yawble Cloud for Yawble Agent first"), (refusal.Code, refusal.Message));
        Assert.Equal(YawbleAgentModel.OwnKey, screens.Status().YawbleAgent!.Mode);
        Assert.Equal("bad_mode", Assert.Throws<BusRefusal>(() => screens.SetMode("yawble-agent", "cloud")).Code);
        Assert.Equal("not_connected", Assert.Throws<BusRefusal>(() => screens.SetMode("yawble-agent", "ownKey")).Code);

        await SignInAsync(Approved(Token));
        screens.SetMode("yawble-agent", "yawbleCloud");
        Assert.Equal(YawbleAgentModel.YawbleCloud, screens.Status().YawbleAgent!.Mode);
        // Kept on the computer: a new instance over the same store reads it.
        Assert.Equal(YawbleAgentModel.YawbleCloud, new YawbleAgentModel(_credentials).Mode);
        Assert.Equal("Bearer " + Token, _model.Resolve().Upstream!.Value);
        Assert.Null(new HostSignInModes(_model).NotReady(AgentCli.YawbleAgent));

        // Back to the own key once there is one.
        _model.SetOwnKey("https://foundry-fake.services.ai.azure.com/openai/v1", "FAKE-foundry-key-for-tests-0000");
        screens.SetMode("yawble-agent", "ownKey");
        Assert.Equal(YawbleAgentModel.OwnKey, _model.Mode);
        Assert.Equal("api-key", _model.Resolve().Upstream!.Header);
    }

    [Fact]
    public async Task CloudSignedOut_DropsTheToken_TheStatusSaysSignInAgain_AndTheNextRunIsRefused()
    {
        await SignInAsync(Approved(Token));
        Screens().SetMode("yawble-agent", "yawbleCloud");
        _model.NoteCloudRefusal("credit", "Your organization is out of Yawble Cloud credit.");

        _model.CloudSignedOut();
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentSite));
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", YawbleAgentModel.CloudSignedOutSentence, null, null, "cloud.example.com"), Cloud());
        // The chosen source stays: the next run is refused with the sentence, never tried with the dead token.
        Assert.Equal(YawbleAgentModel.YawbleCloud, _model.Mode);
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.Resolve().Problem);
        Assert.Equal($"Yawble Agent cannot run: {YawbleAgentModel.CloudNotSignedIn}", ((ICredentialModes)new HostSignInModes(_model)).NotReady(AgentCli.YawbleAgent));
        var tile = SignInCatalog.YawbleAgent(_model);
        Assert.Equal(SignInStatus.NotSignedIn, tile.Status);
        Assert.Contains(YawbleAgentModel.CloudNotSignedIn, tile.Detail);
        _model.CloudSignedOut(); // twice is fine
        Assert.Contains(_log, l => l.Contains("signed this computer out", StringComparison.Ordinal));
        Assert.DoesNotContain("yat_", Readable());

        // Signing in again clears the sentence.
        _cloud.TokenAnswers.Clear();
        await SignInAsync(Approved(Token));
        Assert.Equal(new YawbleCloudAgentStatus("signedIn", null, null, null, "cloud.example.com"), Cloud());
    }

    [Fact]
    public async Task ARefusedCall_IsShownUntilTheNextCallGoesThrough_InMemoryOnly()
    {
        await SignInAsync(Approved(Token));
        _model.NoteCloudRefusal("credit", "Your organization is out of Yawble Cloud credit.\r\nAsk an admin.");
        Assert.Equal(new YawbleCloudAgentStatus("refused", "Your organization is out of Yawble Cloud credit. Ask an admin.", null, null, "cloud.example.com"), Cloud());
        Assert.Equal("credit", _model.CloudRefusal!.Value.Code);
        // Not kept: another instance over the same store has none.
        Assert.Null(new YawbleAgentModel(_credentials).CloudRefusal);
        // Still signed in: the tile says so with the sentence; runs still resolve.
        var tile = SignInCatalog.YawbleAgent(_model);
        Assert.Equal(SignInStatus.NotSignedIn, tile.Status); // the own key is the source in use and has no key
        Screens().SetMode("yawble-agent", "yawbleCloud");
        tile = SignInCatalog.YawbleAgent(_model);
        Assert.Equal(SignInStatus.SignedIn, tile.Status);
        Assert.Contains("out of Yawble Cloud credit", tile.Detail);
        Assert.NotNull(_model.Resolve().Upstream);

        _model.CloudCallOk();
        Assert.Equal(new YawbleCloudAgentStatus("signedIn", null, null, null, "cloud.example.com"), Cloud());
        Assert.DoesNotContain("out of Yawble Cloud credit", SignInCatalog.YawbleAgent(_model).Detail);

        // A sentence carrying a token, or nothing usable, is shown without it.
        _model.NoteCloudRefusal("limit", $"refused for {Token}");
        Assert.Equal("refused for yat_<redacted>", Cloud().Message);
        _model.NoteCloudRefusal("plan", " \u0000 ");
        Assert.Equal("Yawble Cloud refused the model call (plan)", Cloud().Message);
        _model.NoteCloudRefusal("limit", new string('x', 1000));
        Assert.Equal(300, Cloud().Message!.Length);
    }

    [Fact]
    public async Task SigningOut_TellsTheSiteThatGaveTheToken_DropsIt_AndGoesBackToTheOwnKey()
    {
        await SignInAsync(Approved(Token));
        var screens = Screens();
        screens.SetMode("yawble-agent", "yawbleCloud");
        screens.Remove("yawbleCloud");
        var signout = Assert.Single(_cloud.Requests, r => r.Uri.AbsolutePath == "/api/agent/signout");
        Assert.Equal(("POST", new Uri("https://cloud.example.com/api/agent/signout"), "Bearer " + Token), (signout.Method, signout.Uri, signout.Authorization));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Equal(YawbleAgentModel.OwnKey, screens.Status().YawbleAgent!.Mode);
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", null, null, null, "cloud.example.com"), Cloud());

        // A site that cannot be reached: the token is dropped here all the same.
        _cloud.TokenAnswers.Clear();
        await SignInAsync(Approved(Token));
        _cloud.Unreachable = true;
        screens.Remove("yawbleCloud");
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.DoesNotContain("yat_", Readable());
    }

    [Theory]
    [InlineData(429, "slow_down")]
    [InlineData(500, "cloud_refused")]
    [InlineData(403, "cloud_refused")]
    public async Task AStartTheSiteRefuses_IsARefusalWithItsCode_AndNothingPolls(int status, string code)
    {
        _cloud.StartAnswer = Error(status, "x");
        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => Screens().StartYawbleCloudSignInAsync(Ct));
        Assert.Equal(code, refusal.Code);
        Assert.Equal("notSignedIn", Cloud().State);
        Assert.Empty(_cloud.Polls);
    }

    [Theory]
    [InlineData("""{"userCode":"BCDF-GHJK"}""")]
    [InlineData("""{"deviceCode":"dev code","userCode":"BCDF-GHJK"}""")]
    [InlineData("""{"deviceCode":"dev-code-1","userCode":"<script>"}""")]
    [InlineData("""{"deviceCode":"dev-code-1"}""")]
    [InlineData("not json")]
    public async Task AStartAnswerWithoutUsableCodes_IsRefused(string body)
    {
        _cloud.StartAnswer = (200, body);
        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => Screens().StartYawbleCloudSignInAsync(Ct));
        Assert.Equal("cloud_refused", refusal.Code);
        Assert.Equal("notSignedIn", Cloud().State);
        Assert.Empty(_cloud.Polls);
    }

    [Fact]
    public async Task AnUnreachableSite_IsARefusalThatNamesTheHost()
    {
        _cloud.Unreachable = true;
        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => Screens().StartYawbleCloudSignInAsync(Ct));
        Assert.Equal("cloud_unreachable", refusal.Code);
        Assert.Contains("cloud.example.com", refusal.Message);
    }

    [Theory]
    [InlineData("https://evil.example.com/agent/link?code=BCDF-GHJK", "https://cloud.example.com/agent/link?code=BCDF-GHJK")]
    [InlineData("javascript:alert(1)", "https://cloud.example.com/agent/link?code=BCDF-GHJK")]
    [InlineData("https://cloud.example.com/agent/link", "https://cloud.example.com/agent/link?code=BCDF-GHJK")]
    public async Task ThePageToOpen_IsOnTheLinkedSiteOnly(string page, string expected)
    {
        _cloud.StartAnswer = (200, new JsonObject { ["deviceCode"] = "dev-code-1", ["userCode"] = "BCDF-GHJK", ["verificationUriComplete"] = page }.ToJsonString());
        _cloud.TokenAnswers.Enqueue(Approved(Token));
        Assert.Equal(expected, (await Screens().StartYawbleCloudSignInAsync(Ct)).VerificationUrl);
        await _model.CloudSignIn.Polling;
    }

    /// <summary>
    /// One Yawble Agent call through a real gateway whose credentials are the production <see cref="GatewayCredentials"/> over
    /// this model: what the model proxy (the fake cloud) answers reaches the model the way a run's call would.
    /// </summary>
    private async Task<(HttpStatusCode Status, string Body)> RunCallAsync(int status, string body)
    {
        _cloud.ProxyAnswer = (status, body);
        var gatewayCredentials = new GatewayCredentials(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")).EnsureCreated(), keeper: null,
            yawbleAgent: _model);
        using var host = new GatewayHost(gatewayCredentials, new GatewayLog(_db.ConnectionString), new RunTokenRegistry(), new GatewayHostOptions
        {
            Listener = () => new InMemoryGatewayListener(),
            UpstreamHandler = _cloud,
            ConnectDialer = new FakeConnectDialer(),
        });
        await using var gateway = host.Start(new RunGatewaySpec(7, "Alpha/agent1", RunGatewaySpec.VhostsFor("yawble-agent", default), [], TimeSpan.FromHours(1))
            { RunKey = "run-7" }, new NoBus());
        using var client = ProxyClient.For(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://" + Vhosts.YawbleAgent + "/chat/completions")
        {
            Content = new StringContent("""{"model":"gpt-5.4-mini","stream":false,"messages":[]}""", Encoding.UTF8, "application/json"),
            Headers = { { "api-key", gateway.Token.Value } },
        };
        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static string GatewaySentence(string body) => JsonNode.Parse(body)!["error"]!["message"]!.GetValue<string>();

    private async Task SignedInOnTheCloudAsync()
    {
        await SignInAsync(Approved(Token));
        Screens().SetMode("yawble-agent", "yawbleCloud");
        Assert.Equal("signedIn", Cloud().State);
    }

    [Fact]
    public async Task ThroughTheGateway_ACloud401_SignsTheModelOut_AndTheStatusSaysNotSignedIn()
    {
        await SignedInOnTheCloudAsync();

        var (status, _) = await RunCallAsync(401, """{"error":"signed_out","message":"You are signed out of Yawble Cloud; sign in again."}""");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        var proxied = Assert.Single(_cloud.Requests, r => r.Uri.AbsolutePath.Contains("/api/agent/openai/v1/", StringComparison.Ordinal));
        Assert.Equal(("https://cloud.example.com/api/agent/openai/v1/chat/completions", "Bearer " + Token), (proxied.Uri.AbsoluteUri, proxied.Authorization));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentSite));
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", YawbleAgentModel.CloudSignedOutSentence, null, null, "cloud.example.com"), Cloud());
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.Resolve().Problem);
        Assert.DoesNotContain("yat_", Readable());
    }

    [Fact]
    public async Task ThroughTheGateway_ACloudRefusal_IsTheStatusMessage_AndACallThatGoesThroughClearsIt()
    {
        await SignedInOnTheCloudAsync();

        var (status, body) = await RunCallAsync(402, """{"error":"balance_empty","message":"cloud's own words"}""");

        Assert.Equal(HttpStatusCode.PaymentRequired, status);
        var sentence = GatewaySentence(body);
        Assert.Contains("credit is used up", sentence);
        Assert.Equal(new YawbleCloudAgentStatus("refused", sentence, null, null, "cloud.example.com"), Cloud());
        Assert.Equal("balance_empty", _model.CloudRefusal!.Value.Code);
        // Still signed in: the token stays and runs still resolve.
        Assert.Equal(Token, _credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.NotNull(_model.Resolve().Upstream);

        (status, _) = await RunCallAsync(200, """{"id":"c2","choices":[]}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new YawbleCloudAgentStatus("signedIn", null, null, null, "cloud.example.com"), Cloud());
        Assert.Null(_model.CloudRefusal);
        Assert.DoesNotContain("yat_", Readable());
    }

    [Fact]
    public async Task TheGatewaysCredentials_TellTheModelItself()
    {
        // Each of the gateway's three calls reaches the model the screens read.
        await SignedInOnTheCloudAsync();
        var gatewayCredentials = (IGatewayCredentials)new GatewayCredentials(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")).EnsureCreated(),
            keeper: null, yawbleAgent: _model);
        gatewayCredentials.YawbleCloudRefused("cap_reached", "the spending cap is reached");
        Assert.Equal(new YawbleCloudAgentStatus("refused", "the spending cap is reached", null, null, "cloud.example.com"), Cloud());
        gatewayCredentials.YawbleCloudCallOk();
        Assert.Equal("signedIn", Cloud().State);
        gatewayCredentials.YawbleCloudSignedOut();
        Assert.Equal(("notSignedIn", YawbleAgentModel.CloudSignedOutSentence), (Cloud().State, Cloud().Message));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleCloudAgentToken));
    }

    [Fact]
    public async Task TheFakeCredentials_AnswerTheSameShape_WithAFakeSignIn()
    {
        var fake = new FakeModelCredentials { FakeApproveAfter = TimeSpan.Zero };
        Assert.Equal(new YawbleCloudAgentStatus("notSignedIn", null, null, null, FakeModelCredentials.FakeCloudHost), fake.Status().YawbleAgent!.Cloud);
        Assert.Equal("not_signed_in", Assert.Throws<BusRefusal>(() => fake.SetMode("yawble-agent", "yawbleCloud")).Code);
        var start = await fake.StartYawbleCloudSignInAsync(Ct);
        Assert.Equal(FakeModelCredentials.FakeUserCode, start.UserCode);
        Assert.Equal("signedIn", fake.Status().YawbleAgent!.Cloud.State);
        fake.SetMode("yawble-agent", "yawbleCloud");
        Assert.Equal("yawbleCloud", fake.Status().YawbleAgent!.Mode);
        fake.Remove("yawbleCloud");
        Assert.Equal(("ownKey", "notSignedIn"), (fake.Status().YawbleAgent!.Mode, fake.Status().YawbleAgent!.Cloud.State));

        var slow = new FakeModelCredentials { FakeApproveAfter = TimeSpan.FromHours(1) };
        await slow.StartYawbleCloudSignInAsync(Ct);
        Assert.Equal(new YawbleCloudAgentStatus("signingIn", null, FakeModelCredentials.FakeUserCode,
            "https://cloud.example.invalid/agent/link?code=BCDF-GHJK", FakeModelCredentials.FakeCloudHost), slow.Status().YawbleAgent!.Cloud);
        slow.CancelYawbleCloudSignIn();
        Assert.Equal("notSignedIn", slow.Status().YawbleAgent!.Cloud.State);

        var unlinked = new FakeModelCredentials { CloudLinked = false };
        Assert.Equal(new YawbleCloudAgentStatus("notLinked", null, null, null, null), unlinked.Status().YawbleAgent!.Cloud);
        Assert.Equal("not_linked", (await Assert.ThrowsAsync<BusRefusal>(() => unlinked.StartYawbleCloudSignInAsync(Ct))).Code);
        Assert.Equal("not_linked", Assert.Throws<BusRefusal>(() => unlinked.SetMode("yawble-agent", "yawbleCloud")).Code);

        var json = JsonSerializer.Serialize(fake.Status(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"cloud\":{\"state\":\"notSignedIn\",\"message\":null,\"userCode\":null,\"verificationUrl\":null,\"siteHost\":\"cloud.example.invalid\"}", json);
    }
}
