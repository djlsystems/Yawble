using System.Net;
using System.Text;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent's picker list when its CLI on this computer is not signed in: Yawble Cloud's model list (GET {proxy}/models)
/// with the access the Cloud Link gave, sent as the header the gateway puts on its model calls, counted as its own listing
/// ("Yawble Cloud"). The CLI's own listing wins; neither answering, or no access, leaves today's fallback. A fake cloud
/// (HTTP handler) and a fake CLI only; fake tokens.
/// </summary>
public sealed class YawbleCloudModelsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "yat_FAKE-agent-token-for-cloud-models-0000";
    private const string Site = "https://cloud.example.com/";
    private const string Exe = @"C:\fake\yawble-agent.exe";

    private static readonly string[] CloudIds =
    [
        "gpt-5.4-mini", "gpt-5.4-nano", "gpt-5.4", "gpt-5.5", "gpt-5-mini", "gpt-5.1", "gpt-5.2", "gpt-5.6-luna", "gpt-5.6-terra",
        "gpt-5.6-sol", "grok-4.7", "Kimi-K3.1-Pro", "DeepSeek-V4.1-Flash", "gpt-oss-120b",
    ];

    private readonly TempDb _db = new();
    private readonly string _home;
    private readonly YawbleAgentModel _model;
    private readonly List<string> _log = [];
    private YawbleCloudLink? _link;

    public YawbleCloudModelsTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "ya-cloud-models-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var credentials = CredentialService.FileFallback(Path.Combine(_db.Dir, "data"), _db.ConnectionString);
        _model = new YawbleAgentModel(credentials, log: Log) { CloudLink = () => _link };
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private void Log(string line)
    {
        lock (_log) _log.Add(line);
    }

    private void SignIn()
    {
        _link = YawbleCloudLink.From(Site, "inst-42", "desk-1");
        YawbleAgentModelTests.GiveAccess(_model, _link!, Token);
    }

    /// <summary>The CLI on this computer, not signed in: "models --json" exits 1.</summary>
    private static FakeYawbleAgent NotSignedIn() => new() { ExitCode = 1, ModelsOutput = "", Stderr = "error: yawble-agent is not configured" };

    private CliModelListing Cli(FakeYawbleAgent fake) =>
        new(_home, _ => null, fake, cli => cli == AgentCli.YawbleAgent ? Exe : null, timeout: TimeSpan.FromSeconds(3));

    private YawbleCloudModels Cloud(FakeCloud cloud) => new(_model.Resolve, cloud, TimeSpan.FromSeconds(3), Log);

    private ModelCatalog Catalog(FakeYawbleAgent cli, FakeCloud cloud, TimeProvider? clock = null) =>
        new(Cli(cli), clock: clock, cloud: Cloud(cloud));

    private static string OpenAiList(IEnumerable<string> ids) =>
        "{\"object\":\"list\",\"data\":[" + string.Join(",", ids.Select(id => $"{{\"id\":\"{id}\",\"object\":\"model\",\"owned_by\":\"yawble\"}}")) + "]}";

    [Fact]
    public async Task TheCliNotSignedIn_AndTheCloudAnswering_ListsTheCloudsModels_AsItsOwnListing_FromYawbleCloud()
    {
        SignIn();
        var cloud = new FakeCloud(OpenAiList(CloudIds));
        var list = await Catalog(NotSignedIn(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);

        Assert.Equal(CloudIds, list.Models);
        Assert.True(list.Listed);
        Assert.Equal(ModelListFrom.Cloud, list.Source);
        Assert.All(list.Items, i => Assert.Equal((ModelListFrom.Cloud, "Yawble Cloud"), (i.From, i.FromLabel)));
        // A name the cloud does not list is not offered; one it lists is.
        Assert.True(ModelCatalog.IsOffered(list, "gpt-oss-120b", AgentCli.YawbleAgent));
        Assert.False(ModelCatalog.IsOffered(list, "gpt-4o", AgentCli.YawbleAgent));
        Assert.Single(cloud.Requests);
    }

    [Fact]
    public async Task TheCredential_IsSentAsTheGatewaysHeader_ToTheLinkedSitesProxy_AndNeverLogged()
    {
        SignIn();
        var upstream = _model.Resolve().Upstream!;
        var cloud = new FakeCloud(OpenAiList(CloudIds));
        await Catalog(NotSignedIn(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);

        var request = Assert.Single(cloud.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://cloud.example.com/api/agent/openai/v1/models", request.Uri);
        Assert.Equal(YawbleCloudModelSource.Header, upstream.Header);
        Assert.Equal("Bearer " + Token, request.Headers[upstream.Header]);

        // A refusal and a failure are logged by status or type only, never with the token.
        await Catalog(NotSignedIn(), new FakeCloud("{\"error\":\"signed_out\"}", HttpStatusCode.Unauthorized)).ListAsync(AgentCli.YawbleAgent, false, Ct);
        await Catalog(NotSignedIn(), new FakeCloud(throws: new HttpRequestException("refused " + Token))).ListAsync(AgentCli.YawbleAgent, false, Ct);
        Assert.Contains(_log, l => l.Contains("401", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains(nameof(HttpRequestException), StringComparison.Ordinal));
        Assert.DoesNotContain(_log, l => l.Contains("yat_FAKE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheCliAnswering_Wins_AndTheCloudIsNotAsked()
    {
        SignIn();
        var cloud = new FakeCloud(OpenAiList(CloudIds));
        var list = await Catalog(new FakeYawbleAgent(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);

        Assert.Equal(["gpt-5.4-mini", "team-coder"], list.Models);
        Assert.Equal(ModelListFrom.Cli, list.Source);
        Assert.True(list.Listed);
        Assert.Empty(cloud.Requests);
    }

    [Fact]
    public async Task NeitherAnswering_LeavesTodaysFallback()
    {
        SignIn();
        foreach (var cloud in new[]
        {
            new FakeCloud("{\"error\":\"no_credit\"}", HttpStatusCode.PaymentRequired),
            new FakeCloud("{\"object\":\"list\",\"data\":[]}"),
            new FakeCloud("not json"),
            new FakeCloud(throws: new HttpRequestException("no route")),
            new FakeCloud(throws: new TaskCanceledException("timed out")),
        })
        {
            var list = await Catalog(NotSignedIn(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);
            Assert.Equal(ModelCatalog.YawbleAgentModels, list.Models);
            Assert.Equal(ModelListFrom.Builtin, list.Source);
            Assert.False(list.Listed);
            Assert.Single(cloud.Requests);
        }
    }

    [Fact]
    public async Task NoLinkCredential_SendsNothing_AndLeavesTheFallback()
    {
        var cloud = new FakeCloud(OpenAiList(CloudIds));
        // Not linked.
        var notLinked = await Catalog(NotSignedIn(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);
        // Linked, but the site has given no access yet.
        _link = YawbleCloudLink.From(Site, "inst-42", "desk-1");
        var waiting = await Catalog(NotSignedIn(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);
        // Given, then turned off for this computer.
        YawbleAgentModelTests.GiveAccess(_model, _link!, Token);
        _model.Access.SetAllowed(false);
        var off = await Catalog(NotSignedIn(), cloud).ListAsync(AgentCli.YawbleAgent, false, Ct);

        foreach (var list in new[] { notLinked, waiting, off })
        {
            Assert.Equal(ModelCatalog.YawbleAgentModels, list.Models);
            Assert.False(list.Listed);
        }
        Assert.Empty(cloud.Requests);
    }

    [Fact]
    public async Task TheCloudsList_IsCachedLikeTheClis_AndRefreshAsksAgain()
    {
        SignIn();
        var clock = new FakeClock();
        var cli = NotSignedIn();
        var cloud = new FakeCloud(OpenAiList(CloudIds));
        var catalog = Catalog(cli, cloud, clock);

        await catalog.ListAsync(AgentCli.YawbleAgent, false, Ct);
        var hit = await catalog.ListAsync(AgentCli.YawbleAgent, false, Ct);
        Assert.Equal(CloudIds, hit.Models);
        Assert.Single(cloud.Requests);
        Assert.Single(cli.Commands);

        cloud.Body = OpenAiList(["gpt-5.5", "gpt-oss-120b"]);
        var refreshed = await catalog.ListAsync(AgentCli.YawbleAgent, true, Ct);
        Assert.Equal(["gpt-5.5", "gpt-oss-120b"], refreshed.Models);
        Assert.Equal(2, cloud.Requests.Count);
        Assert.Equal(2, cli.Commands.Count);

        clock.Now += ModelCatalog.CacheFor + TimeSpan.FromSeconds(1);
        await catalog.ListAsync(AgentCli.YawbleAgent, false, Ct);
        Assert.Equal(3, cloud.Requests.Count);
    }

    [Fact]
    public async Task OtherAgents_NeverAskTheCloud()
    {
        SignIn();
        var cloud = new FakeCloud(OpenAiList(CloudIds));
        var catalog = new ModelCatalog(cloud: Cloud(cloud));
        foreach (var cli in new[] { AgentCli.Codex, AgentCli.Claude, AgentCli.Copilot, AgentCli.Grok })
            Assert.False((await catalog.ListAsync(cli, false, Ct)).Listed);
        Assert.Empty(cloud.Requests);
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed record SeenRequest(HttpMethod Method, string Uri, IReadOnlyDictionary<string, string> Headers);

    /// <summary>Yawble Cloud's model proxy, faked: one answer (or an exception) for every request, each request recorded.</summary>
    internal sealed class FakeCloud(string body = "", HttpStatusCode status = HttpStatusCode.OK, Exception? throws = null) : HttpMessageHandler
    {
        public string Body { get; set; } = body;
        public List<SeenRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            lock (Requests) Requests.Add(new SeenRequest(request.Method, request.RequestUri!.AbsoluteUri, headers));
            if (throws is not null) throw throws;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }
    }
}
