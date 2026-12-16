using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Policy;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// One Needs you entry for a card's or run's hosts (0080): request_host takes several hosts in one call, each
/// read or refused with its reason (the bypass inputs); one member's asks from one card (or deliverable) are one item, a
/// grouped answer answers only the hosts it lists, two cards' asks are never one item, a host already allowed or denied is
/// not asked again. Fakes only: a temporary database (TestTemp's TempDb), a fake clock and a recording tell.
/// </summary>
public sealed class NetworkAskGroupTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly PolicyStore _policies;
    private readonly List<(string Team, string Member, string Text)> _told = [];
    private readonly NetworkAskService _asks;
    private readonly long _alpha, _priya, _bo;

    public NetworkAskGroupTests()
    {
        _policies = new PolicyStore(_db.ConnectionString);
        var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
        _asks = new NetworkAskService(_db.ConnectionString,
            new StoreNetworkPolicy(_policies, (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)),
            (team, member, text, _, _) =>
            {
                lock (_told) _told.Add((team, member, text));
                return Task.CompletedTask;
            },
            _clock) { NoticeWindow = TimeSpan.Zero };
        _alpha = Insert("INSERT INTO teams (name, created_at) VALUES ('Alpha', 't') RETURNING id;");
        Member(_alpha, "Manager", "manager");
        _priya = Member(_alpha, "Priya", "member");
        _bo = Member(_alpha, "Bo", "member");
    }

    public void Dispose() => _db.Dispose();

    private long Member(long team, string name, string role) =>
        Insert("INSERT INTO members (team_id, name, role, created_at) VALUES ($t, $n, $r, 't') RETURNING id;", ("$t", team), ("$n", name), ("$r", role));

    private long Card(string member, long deliverable) =>
        Insert("INSERT INTO board_cards (team, member, title, status, lane, deliverable, created_at, updated_at) VALUES ('Alpha', $m, 'Restore', 'running', $l, $d, 't', 't') RETURNING id;",
            ("$m", member), ("$l", Lanes.InProgress), ("$d", deliverable));

    private void Run(long member, long deliverable)
    {
        Insert("INSERT OR IGNORE INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES ($d, 'x', '{}', 'person', $d, 0, 't') RETURNING 0;", ("$d", deliverable));
        Insert("INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES ($m, 1, $d, $d, 1, 'running', 't', 't') RETURNING id;",
            ("$m", member), ("$d", deliverable));
    }

    private long Insert(string sql, params (string, object)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private MemberRef Priya => new(_priya, _alpha, "Alpha", "Priya", MemberRole.Member);
    private MemberRef Bo => new(_bo, _alpha, "Alpha", "Bo", MemberRole.Member);

    private IReadOnlyList<string> Loosen(long member) => _policies.GetMember(member).Loosen.Network?.AllowHosts ?? [];

    private List<string> Hosts() => _asks.Asks().Select(a => a.Host).Order(StringComparer.Ordinal).ToList();

    // ------------------------------------------------------------------ the host list: each bypass input

    [Fact]
    public void AHostList_IsNormalised_OrEachEntryRefusedWithItsReason()
    {
        var list = NetworkAskFilter.ParseHosts([
            "api.nuget.org", "API.NuGet.org", "api.nuget.org.", // a repeat, mixed case, a trailing dot: one host
            "https://registry.npmjs.org/some/path?x=1",          // a scheme and a path: its host
            "pypi.org/",                                          // a trailing slash
            "files.pythonhosted.org:443",                         // a port
            "10.0.0.5", "[fd00::1]",                              // IP literals
            "", " ,, ",                                           // empty entries: skipped
            "printer.local", "api.anthropic.com",                 // a private name, a vendor host
        ]);

        Assert.Equal(["api.nuget.org", "registry.npmjs.org"], list.Hosts);
        var refused = list.Refused.ToDictionary(r => r.Given, r => r.Problem);
        Assert.Equal(["pypi.org/", "files.pythonhosted.org:443", "10.0.0.5", "[fd00::1]", "printer.local", "api.anthropic.com"], refused.Keys);
        Assert.Contains("not a host name", refused["pypi.org/"]);
        Assert.Contains("not a host name", refused["files.pythonhosted.org:443"]);
        Assert.Contains("IP address", refused["10.0.0.5"]);
        Assert.Contains("IP address", refused["[fd00::1]"]);
        Assert.Contains("private-network", refused["printer.local"]);
        Assert.Contains("model vendor", refused["api.anthropic.com"]);
    }

    [Fact]
    public void AHostList_SplitsOnCommasAndSpaces()
    {
        Assert.Equal(["a.example.com", "b.example.com", "c.example.com"], NetworkAskFilter.ParseHosts(["a.example.com, b.example.com c.example.com;"]).Hosts);
    }

    [Fact]
    public void NoHost_OrMoreThanTheMax_RefusesTheWholeList()
    {
        Assert.Contains("no host was given", Assert.Throws<ArgumentException>(() => NetworkAskFilter.ParseHosts(["", " , "])).Message);
        var many = Enumerable.Range(1, NetworkAskFilter.MaxHostsPerRequest + 1).Select(i => (string?)$"h{i}.example.com").ToList();
        Assert.Equal(100, NetworkAskFilter.MaxHostsPerRequest);
        Assert.Contains($"the limit is {NetworkAskFilter.MaxHostsPerRequest} hosts per request", Assert.Throws<ArgumentException>(() => NetworkAskFilter.ParseHosts(many)).Message);
        Assert.Equal(NetworkAskFilter.MaxHostsPerRequest, NetworkAskFilter.ParseHosts(many.Take(NetworkAskFilter.MaxHostsPerRequest)).Hosts.Count);
    }

    // ------------------------------------------------------------------ request_host with several hosts

    [Fact]
    public void SeveralHostsInOneCall_AreOneItem_AndTheRefusedOnesAreSaid()
    {
        var card = Card("Priya", 40);
        var text = _asks.RequestFromAgent(Priya, ["api.nuget.org", "registry.npmjs.org", "API.NUGET.ORG", "10.0.0.5", ""], "restore packages", 40, 41);

        Assert.StartsWith("asked: the person is asked to allow api.nuget.org and registry.npmjs.org in one Needs you entry", text);
        Assert.Contains("'10.0.0.5': refused:", text);
        Assert.Contains("blocked on api.nuget.org and registry.npmjs.org", text);
        var asks = _asks.Asks();
        Assert.Equal(2, asks.Count);
        Assert.All(asks, a => Assert.Equal($"c:{card}", a.AskGroup));
        Assert.All(asks, a => Assert.Equal(card, NetworkAskService.ToJson(a)["card"]!.GetValue<long>()));
        Assert.All(asks, a => Assert.Equal("restore packages", a.Reason));
    }

    [Fact]
    public void TheSingleHostForm_StillWorks_AndAHostListingSeveralIsSplit()
    {
        Assert.StartsWith("asked: the person is asked to allow api.nuget.org (network request", _asks.RequestFromAgent(Priya, "api.nuget.org", "restore", 40, 41));
        Assert.StartsWith("asked: the person is asked to allow pypi.org and files.pythonhosted.org in one Needs you entry",
            _asks.RequestFromAgent(Priya, "pypi.org, files.pythonhosted.org", "pip install", 40, 42));
        Assert.Equal(["api.nuget.org", "files.pythonhosted.org", "pypi.org"], Hosts());
        Assert.Single(_asks.Asks().Select(a => a.AskGroup).Distinct()); // one deliverable, no card: "d:40"
        Assert.Equal("d:40", _asks.Asks()[0].AskGroup);
    }

    [Fact]
    public void MoreThanTheMax_AsksNothing()
    {
        var many = Enumerable.Range(1, NetworkAskFilter.MaxHostsPerRequest + 1).Select(i => (string?)$"h{i}.example.com").ToList();
        Assert.Throws<ArgumentException>(() => _asks.RequestFromAgent(Priya, many, "everything", 40, 41));
        Assert.Empty(_asks.Asks(pendingOnly: false));
    }

    [Fact]
    public async Task AHostAlreadyAllowed_OrDenied_IsNotAskedAgain()
    {
        _asks.RequestFromAgent(Priya, "api.nuget.org", "restore", 30, 31);
        _asks.RequestFromAgent(Priya, "evil.example.com", "something", 32, 33);
        await _asks.AnswerAsync(_asks.Asks().Single(a => a.Host == "api.nuget.org").Id, NetworkAskChoices.Agent, null, Ct);
        await _asks.AnswerAsync(_asks.Asks().Single(a => a.Host == "evil.example.com").Id, NetworkAskChoices.Deny, null, Ct);

        var text = _asks.RequestFromAgent(Priya, ["api.nuget.org", "evil.example.com", "registry.npmjs.org"], "restore", 40, 41);

        Assert.Contains("api.nuget.org: already allowed for you (from your next run at the latest); not asked again.", text);
        Assert.Contains("a 502 \"name did not resolve\" means it IS allowed and its name does not exist in DNS: do not ask again, report it to the Manager.", text);
        Assert.Contains("403 \"host not on this agent's allowlist\" for it, hand back blocked on it", text);
        Assert.Contains("evil.example.com: refused: the person denied it for you", text);
        Assert.Equal(["registry.npmjs.org"], Hosts());
    }

    [Fact]
    public void ACardsHosts_AreOneItem_EvenPastTheItemCap()
    {
        Card("Priya", 40);
        var hosts = Enumerable.Range(1, NetworkAskService.MaxWaitingPerMember + 3).Select(i => (string?)$"h{i}.example.com").ToList();
        _asks.RequestFromAgent(Priya, hosts, "a mirror per host", 40, 41);
        Assert.Equal(hosts.Count, _asks.Asks().Count); // one item, so the cap on items does not cut it

        // Nine more items (asks from other deliverables, no card): ten items now wait, so an eleventh is refused.
        for (var d = 50; d < 59; d++) _asks.RequestFromAgent(Priya, $"x{d}.example.com", "other", d, d + 1);
        Assert.Contains("already wait for the person", _asks.RequestFromAgent(Priya, "x60.example.com", "one more", 60, 61));
        Assert.StartsWith("asked:", _asks.RequestFromAgent(Priya, "h99.example.com", "the card again", 40, 42)); // joins its item
    }

    // ------------------------------------------------------------------ the run's refusals join its card's item

    [Fact]
    public void TheRunsRefusals_JoinItsCardsItem()
    {
        var card = Card("Priya", 40);
        Run(_priya, 40);
        _asks.RequestFromAgent(Priya, "api.nuget.org", "restore", 40, 41);
        Assert.Equal(HostAskOutcome.Asked, _asks.Refused("Alpha/Priya", "registry.npmjs.org", "CONNECT", null));
        Assert.Equal(HostAskOutcome.Asked, _asks.Refused("Alpha/Bo", "pypi.org", "CONNECT", null)); // Bo has no run: no group

        Assert.All(_asks.Asks().Where(a => a.MemberName == "Priya"), a => Assert.Equal($"c:{card}", a.AskGroup));
        Assert.Null(_asks.Asks().Single(a => a.MemberName == "Bo").AskGroup);
    }

    // ------------------------------------------------------------------ the grouped answer

    [Fact]
    public async Task AllowOnTheItem_AllowsEveryListedHost_AndNoOther()
    {
        Card("Priya", 40);
        _asks.RequestFromAgent(Priya, ["api.nuget.org", "registry.npmjs.org", "pypi.org"], "restore", 40, 41);
        var shown = _asks.Asks().Where(a => a.Host != "pypi.org").Select(a => a.Id).ToList(); // what the person saw

        var r = await _asks.AnswerGroupAsync(shown[0], shown, NetworkAskChoices.Agent, null, domain: false, Ct);

        Assert.Equal(["api.nuget.org", "registry.npmjs.org"], Loosen(_priya).Order(StringComparer.Ordinal));
        Assert.Equal("api.nuget.org, registry.npmjs.org", r["allowed"]!.GetValue<string>());
        Assert.Equal(["pypi.org"], Hosts()); // not listed: still waiting, not allowed
    }

    [Fact]
    public async Task DenyOnTheItem_DeniesEachHost_AndTellsTheMemberOnce()
    {
        Card("Priya", 40);
        _asks.RequestFromAgent(Priya, ["api.nuget.org", "registry.npmjs.org"], "restore", 40, 41);
        var ids = _asks.Asks().Select(a => a.Id).ToList();

        await _asks.AnswerGroupAsync(ids[0], ids, NetworkAskChoices.Deny, null, domain: false, Ct);

        Assert.Empty(_asks.Asks());
        Assert.Equal(2, _asks.Asks(pendingOnly: false).Count(a => a.State == "denied")); // each host's decision on its own
        var told = Assert.Single(_told);
        Assert.Contains("api.nuget.org and registry.npmjs.org", told.Text);
        Assert.Empty(Loosen(_priya));
    }

    [Fact]
    public async Task TwoCardsAsks_AreNeverOneItem_EvenUnderOneDomain()
    {
        Card("Priya", 40);
        Card("Priya", 50);
        _asks.RequestFromAgent(Priya, ["crl3.digicert.com"], "card one", 40, 41);
        _asks.RequestFromAgent(Priya, ["ocsp.digicert.com"], "card two", 50, 51);
        var asks = _asks.Asks();
        Assert.NotEqual(asks[0].AskGroup, asks[1].AskGroup);

        var e = await Assert.ThrowsAsync<ArgumentException>(() => _asks.AnswerGroupAsync(asks[0].Id, [asks[0].Id, asks[1].Id], NetworkAskChoices.Agent, null, false, Ct));
        Assert.Contains("answer it on its own", e.Message);
        Assert.Empty(Loosen(_priya));
        Assert.Equal(2, _asks.Asks().Count);
    }

    [Fact]
    public async Task AnotherMembersAsk_IsNeverInTheItem()
    {
        Card("Priya", 40);
        _asks.RequestFromAgent(Priya, ["api.nuget.org", "registry.npmjs.org"], "restore", 40, 41);
        _asks.RequestFromAgent(Bo, "pypi.org", "pip", 40, 42);
        var ids = _asks.Asks().Select(a => a.Id).ToList();

        await Assert.ThrowsAsync<ArgumentException>(() => _asks.AnswerGroupAsync(ids[0], ids, NetworkAskChoices.Agent, null, false, Ct));
        Assert.Empty(Loosen(_priya));
        Assert.Empty(Loosen(_bo));
    }

    [Fact]
    public async Task TheDomainAllow_IsRefusedForAnItemOverSeveralDomains()
    {
        Card("Priya", 40);
        _asks.RequestFromAgent(Priya, ["crl3.digicert.com", "api.nuget.org"], "restore", 40, 41);
        var ids = _asks.Asks().Select(a => a.Id).ToList();

        var e = await Assert.ThrowsAsync<ArgumentException>(() => _asks.AnswerGroupAsync(ids[0], ids, NetworkAskChoices.Agent, null, domain: true, Ct));
        Assert.Contains("not under one domain", e.Message);
        Assert.Empty(Loosen(_priya));
    }

    // ------------------------------------------------------------------ hosts named on a card

    [Fact]
    public async Task ACardsNamedHosts_AreAskedInOneItem_SkippingThoseAlreadyAllowed()
    {
        _asks.RequestFromAgent(Priya, "api.nuget.org", "restore", 30, 31);
        await _asks.AnswerAsync(_asks.Asks().Single().Id, NetworkAskChoices.Agent, null, Ct);

        var line = _asks.AskForCard("Alpha", "Priya", 77, "Restore the packages", ["api.nuget.org", "registry.npmjs.org", "pypi.org"], 40, 41);

        Assert.Equal("Card 77's hosts: the person is asked to allow registry.npmjs.org and pypi.org for Priya in one Needs you entry; already allowed: api.nuget.org.", line);
        Assert.All(_asks.Asks(), a => Assert.Equal("c:77", a.AskGroup));
        Assert.All(_asks.Asks(), a => Assert.Equal("named on card 77: Restore the packages", a.Reason));
        Assert.Null(_asks.AskForCard("Alpha", "Priya", 78, "None", [], 40, 41));
        Assert.Null(_asks.AskForCard("Alpha", "Nobody", 79, "Gone", ["pypi.org"], 40, 41));
    }

    [Fact]
    public void ACardsHosts_AreStored_Replaced_AndDeletedWithTheTeam()
    {
        var store = new BoardStore(_db.ConnectionString);
        var card = Card("Priya", 40);
        store.SetHosts(card, ["registry.npmjs.org", "api.nuget.org"]);
        Assert.Equal(["registry.npmjs.org", "api.nuget.org"], store.Hosts(card)); // in the order given
        store.SetHosts(card, ["pypi.org"]);
        Assert.Equal(["pypi.org"], store.Hosts(card));
        store.SetHosts(card, []);
        Assert.Empty(store.Hosts(card));
        store.SetHosts(card, ["pypi.org"]);
        store.DeleteTeam(_alpha);
        Assert.Empty(store.Hosts(card));
    }
}

/// <summary>
/// The Manager names a card's hosts (board plan / edit hosts, each checked as request_host checks it) and telling a
/// member the card asks those not already allowed in one Needs you entry; the member's request_host with hosts joins it.
/// Through the bus tools (McpBusServer), with a scripted runner.
/// </summary>
public sealed class NetworkAskCardHostsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string Text, bool Error)> Call(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheManagerNamesHosts_AndTellingTheMemberAsksThemInOneEntry()
    {
        using var db = new TempDb();
        var boardStore = new BoardStore(db.ConnectionString);
        string? badPlan = null, planned = null, badEdit = null, told = null, requested = null;
        long cardId = 0;
        var cardIdent = "";
        var managerRuns = 0;
        var adaRan = false;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (Interlocked.Increment(ref managerRuns) > 1) return RunResult.Ok;
                badPlan = (await Call(run, "board", new { action = "plan", title = "Restore", hosts = new[] { "api.nuget.org", "10.0.0.5" } })).Text;
                planned = (await Call(run, "board", new { action = "plan", title = "Restore", body = "restore the packages", hosts = new[] { "API.nuget.org", "https://registry.npmjs.org/x", "api.nuget.org" } })).Text;
                cardIdent = System.Text.RegularExpressions.Regex.Match(planned, @"card ([A-Z0-9]+-\d+)").Groups[1].Value;
                cardId = Yawble.Core.Teams.Ident.Read(cardIdent)!.Number;
                badEdit = (await Call(run, "board", new { action = "edit", card = cardIdent, hosts = new[] { "pypi.org:443" } })).Text;
                told = (await Call(run, "tell", new { member = "Ada", instruction = "Restore the packages", card = cardIdent })).Text;
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) =>
            {
                if (adaRan) return RunResult.Ok;
                adaRan = true;
                requested = (await Call(run, "request_host", new { hosts = new[] { "pypi.org", "files.pythonhosted.org" }, reason = "pip install" })).Text;
                return RunResult.Ok;
            });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        engine.Board = new BoardService(boardStore, engine);
        var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
        var asks = new NetworkAskService(db.ConnectionString,
            new StoreNetworkPolicy(new PolicyStore(db.ConnectionString), (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)),
            (_, _, _, _, _) => Task.CompletedTask);
        engine.NetworkAsks = asks;
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "plan the restore", ct: Ct);
        await Wait.UntilAsync(() => requested is not null && told is not null, "the Manager told Ada and Ada asked");

        Assert.Contains("'10.0.0.5': ", badPlan);
        Assert.Single(boardStore.Cards("Alpha"), c => c.Title == "Restore"); // the bad plan made no card
        Assert.Contains("api.nuget.org, registry.npmjs.org", planned);
        Assert.Contains("'pypi.org:443': ", badEdit);
        Assert.Equal(["api.nuget.org", "registry.npmjs.org"], boardStore.Hosts(cardId)); // the bad edit wrote nothing
        Assert.Contains($"Card {cardId}'s hosts: the person is asked to allow api.nuget.org and registry.npmjs.org for Ada in one Needs you entry", told);
        Assert.StartsWith("asked: the person is asked to allow pypi.org and files.pythonhosted.org in one Needs you entry", requested);

        var waiting = asks.Asks();
        Assert.Equal(["api.nuget.org", "files.pythonhosted.org", "pypi.org", "registry.npmjs.org"], waiting.Select(a => a.Host).Order(StringComparer.Ordinal));
        Assert.All(waiting, a => Assert.Equal($"c:{cardId}", a.AskGroup)); // the card's hosts and Ada's own: one item
    }

    [Fact]
    public void TheTools_OfferHostLists()
    {
        var tools = McpBusServer.ToolList().Select(n => n!.AsObject()).ToList();
        var requestHost = tools.Single(o => o["name"]!.GetValue<string>() == "request_host");
        Assert.Equal(["reason"], requestHost["inputSchema"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("array", requestHost["inputSchema"]!["properties"]!["hosts"]!["type"]!.GetValue<string>());
        Assert.Contains("ONE call", requestHost["description"]!.GetValue<string>());
        var board = tools.Single(o => o["name"]!.GetValue<string>() == "board");
        Assert.Equal("array", board["inputSchema"]!["properties"]!["hosts"]!["type"]!.GetValue<string>());
    }
}
