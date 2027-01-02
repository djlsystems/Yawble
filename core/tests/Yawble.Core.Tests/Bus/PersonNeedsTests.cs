using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The Manager's list of what a deliverable will need from the person: the person_needs tool, its limits, each line's
/// state read from the request itself, and needs.outlook. A line allows nothing. Fakes only.
/// </summary>
public class PersonNeedsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);

    private static async Task<(string Text, bool Error)> Call(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    private static object Line(string key, string kind = "other", string what = "Something is needed", object? request = null) =>
        new { key, kind, what, request };

    private static object Lines(params object[] lines) => new { lines };

    private sealed class Rig : IAsyncDisposable
    {
        public TaskFixture F = null!;
        public DeliverableExpiryTests.ManualClock Clock = new(T0);
        public BusEngine Engine = null!;
        public BoardStore Board = null!;
        private RpcDispatcher _rpc = null!;
        private Func<RunContext, Task>? _next;

        public static async Task<Rig> Make()
        {
            var r = new Rig { F = new TaskFixture() };
            var db = r.F.Db;
            var runner = new ScriptedRunner();
            Func<RunContext, CancellationToken, Task<RunResult>> script = async (run, _) =>
            {
                var next = Interlocked.Exchange(ref r._next, null);
                if (next is not null) await next(run);
                return RunResult.Ok;
            };
            runner.On("Alpha/Manager", script).On("Alpha/Ada", script);
            r.Engine = new BusEngine(new BusStore(db.ConnectionString, r.Clock), runner,
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 4 });
            // The fixture's team has no members yet.
            using (var store = db.OpenStore())
            {
                var manager = store.AddMember(r.F.TeamId, "Manager", MemberRole.Manager, "claude", null);
                store.Subscribe(manager.Qualified, MessageTypes.Instruction(manager));
                foreach (var type in MessageTypes.ManagerWatches) store.Subscribe(manager.Qualified, type);
                store.InitCursor(manager.Qualified);
            }
            await r.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            r.Engine.Integrations = new IntegrationService(db.ConnectionString, r.Engine) { HostTasks = new HostTaskRpc(r.F.Svc, _ => ["main"]) };
            var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
            r.Engine.NetworkAsks = new NetworkAskService(db.ConnectionString,
                new StoreNetworkPolicy(new PolicyStore(db.ConnectionString), (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)),
                (_, _, _, _, _) => Task.CompletedTask) { NoticeWindow = TimeSpan.Zero };
            r.Board = new BoardStore(db.ConnectionString);
            r.Engine.Board = new BoardService(r.Board, r.Engine);
            await r.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(r.Engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, r.Engine), terminals, 16_384);
            r._rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui);
            return r;
        }

        public Task Quiet() => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "quiet");

        /// <summary>Runs <paramref name="work"/> in a run of the member: a new deliverable, or the one <paramref name="deliverable"/> names.</summary>
        public async Task<long> Run(Func<RunContext, Task> work, long? deliverable = null, string member = "Manager")
        {
            Exception? failed = null;
            var ran = false;
            _next = async run =>
            {
                try { await work(run); }
                catch (Exception e) { failed = e; }
                ran = true;
            };
            var sent = await Engine.PersonTellAsync("Alpha", member, "go", deliverable, Ct);
            await Wait.UntilAsync(() => Task.FromResult(ran), "the run");
            await Quiet();
            if (failed is not null) throw new InvalidOperationException("the run's work failed", failed);
            return sent.CorrelationId;
        }

        /// <summary>One person_needs call in a run of the Manager.</summary>
        public async Task<(string Text, bool Error)> Needs(object args, long deliverable)
        {
            (string, bool) answer = default;
            await Run(async run => answer = await Call(run, "person_needs", args), deliverable);
            return answer;
        }

        public async Task<JsonObject> Rpc(string method, object? args = null) =>
            (await _rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct))!.AsObject();

        public async Task<JsonObject> Outlook() => await Rpc("needs.outlook");

        /// <summary>The bell's needsYou, and its alerts of the kind.</summary>
        public async Task<(int NeedsYou, List<JsonObject> Alerts)> Bell(string kind)
        {
            var overview = await Rpc("app.overview");
            return (overview["needsYou"]!.GetValue<int>(), [.. overview["alerts"]!.AsArray().Select(a => a!.AsObject()).Where(a => a["kind"]!.GetValue<string>() == kind)]);
        }

        public Task Dismiss(JsonObject alert) => Rpc("alerts.dismiss",
            new { kind = alert["kind"]!.GetValue<string>(), id = alert["id"]!.GetValue<string>(), fingerprint = alert["fingerprint"]!.GetValue<string>() });

        public Task<string> NeedsYouTool() => new Yawble.Core.Concierge.ConciergeReadTools(Engine, (method, p, ct) => _rpc.DispatchAsync(method, p, ct), remote: false)
            .CallAsync(Yawble.Core.Concierge.ConciergeReadTools.NeedsYou, [], Ct);

        /// <summary>The outlook's row of the deliverable whose number is <paramref name="deliverable"/>.</summary>
        public static JsonObject Of(JsonObject outlook, long deliverable) => outlook["teams"]!.AsArray()
            .SelectMany(t => t!["deliverables"]!.AsArray()).Select(d => d!.AsObject())
            .Single(d => Ident.Read(d["deliverable"]!.GetValue<string>())!.Number == deliverable);

        public long Insert(string sql, params (string, object?)[] args)
        {
            using var c = new SqliteConnection(F.Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql + " SELECT last_insert_rowid();";
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            return (long)cmd.ExecuteScalar()!;
        }

        public long HostAsk(long? deliverable, string host, string state = "pending", long? team = null) => Insert(
            "INSERT INTO network_asks (at, team_id, member, host, count, last_seen, deliverable, state) VALUES ($at, $t, 'Alpha/Ada', $h, 1, $at, $d, $s);",
            ("$at", "2031-03-04T20:00:00Z"), ("$t", team ?? F.TeamId), ("$h", host), ("$d", deliverable), ("$s", state));

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            F.Dispose();
        }
    }

    private static string[] Keys(JsonObject row) => [.. row["lines"]!.AsArray().Select(l => l!["key"]!.GetValue<string>())];

    private static JsonObject LineOf(JsonObject row, string key) => row["lines"]!.AsArray().Select(l => l!.AsObject()).Single(l => l["key"]!.GetValue<string>() == key);

    // ------------------------------------------------------------------ the limits

    [Theory]
    [InlineData("""{}""", "lines")]
    [InlineData("""{"lines":null}""", "lines")]
    [InlineData("""{"lines":"none"}""", "lines")]
    [InlineData("""{"lines":[1]}""", "object")]
    [InlineData("""{"lines":[{"kind":"other","what":"x"}]}""", "key")]
    [InlineData("""{"lines":[{"key":"A","kind":"other","what":"x"}]}""", "a-z")]
    [InlineData("""{"lines":[{"key":"a","kind":"money","what":"x"}]}""", "kind")]
    [InlineData("""{"lines":[{"key":"a","kind":"other"}]}""", "what")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"   "}]}""", "blank")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":7}]}""", "text")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"one\ntwo"}]}""", "line break")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"x","when":""}]}""", "blank")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"x","done":"yes"}]}""", "done")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"x","cards":"1"}]}""", "cards")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"x","request":"98"}]}""", "request")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"x","state":"done"}]}""", "state")]
    [InlineData("""{"lines":[{"key":"a","kind":"other","what":"x"},{"key":"a","kind":"other","what":"y"}]}""", "two lines")]
    public void AWrongList_IsRefused_WithTheReason(string json, string said)
    {
        var refusal = Assert.Throws<BusRefusal>(() => PersonNeedRules.Read(JsonNode.Parse(json)!["lines"], (_, _) => 1));
        Assert.Contains(said, refusal.Message);
    }

    [Fact]
    public void TheLimits_AreTheLastAllowed_AndOneMore()
    {
        static IReadOnlyList<PersonNeedLine> Read(params object[] lines) => PersonNeedRules.Read(JsonSerializer.SerializeToNode(lines), (n, _) => n!.GetValue<long>());
        Assert.Empty(Read());
        Assert.Equal(20, Read([.. Enumerable.Range(0, 20).Select(i => Line($"k{i}"))]).Count);
        Assert.Throws<BusRefusal>(() => Read([.. Enumerable.Range(0, 21).Select(i => Line($"k{i}"))]));
        Assert.Equal(160, Read(Line("a", what: "  " + new string('x', 160) + "  ")).Single().What.Length); // trimmed first
        Assert.Throws<BusRefusal>(() => Read(Line("a", what: new string('x', 161))));
        Read(Line(new string('k', 40)));
        Assert.Throws<BusRefusal>(() => Read(Line(new string('k', 41))));
        Read(new { key = "a", kind = "other", what = "x", when = new string('w', 80), cards = Enumerable.Range(1, 20).ToArray() });
        Assert.Throws<BusRefusal>(() => Read(new { key = "a", kind = "other", what = "x", when = new string('w', 81) }));
        Assert.Throws<BusRefusal>(() => Read(new { key = "a", kind = "other", what = "x", cards = Enumerable.Range(1, 21).ToArray() }));
        var unset = Read(new { key = "a", kind = "other", what = "x", when = (string?)null, cards = (int[]?)null, request = (string?)null, done = (bool?)null }).Single();
        Assert.Equal((null, 0, null, false), (unset.When, unset.Cards.Count, unset.Request, unset.Done));
    }

    [Fact]
    public async Task ARefusedCall_StoresNothing_AndAMemberIsRefused()
    {
        await using var r = await Rig.Make();
        (string Text, bool Error) member = default, long_ = default, shown = default;
        var d = await r.Run(async run => await Call(run, "person_needs", Lines(Line("kept"))));
        long_ = await r.Needs(Lines(Line("a"), Line("b", what: new string('x', 161))), d);
        await r.Run(async run => member = await Call(run, "person_needs", Lines(Line("mine"))), member: "Ada");
        shown = await r.Needs(new { action = "show" }, d);
        Assert.True(long_.Error);
        Assert.Contains("Nothing was stored", long_.Text);
        Assert.True(member.Error);
        Assert.Contains("only the Manager", member.Text);
        Assert.Contains("- kept [other] expected", shown.Text);
        Assert.DoesNotContain("- a [", shown.Text);
    }

    [Fact]
    public async Task AKeyEndingInALineBreak_IsRefused_AndNothingOfTheCallIsStored()
    {
        await using var r = await Rig.Make();
        (string Text, bool Error) set = default;
        var d = await r.Run(async run => set = await Call(run, "person_needs", Lines(Line("load-test\n"), Line("load-test"))));
        var shown = await r.Needs(new { action = "show" }, d);
        Assert.True(set.Error);
        Assert.Contains("a-z", set.Text);
        Assert.DoesNotContain("load-test", shown.Text);
    }

    // ------------------------------------------------------------------ safety

    [Fact]
    public async Task AnExpectedLine_LetsNothingRun_TheProgramIsStillAskedFor()
    {
        await using var r = await Rig.Make();
        var request = new { program = StandInTask.ProgramName, args = new[] { StandInTask.ScriptArgument, "scripts/run.task" }, reason = "Publish." };
        (string Text, bool Error) listed = default, asked = default;
        var d = await r.Run(async run =>
        {
            listed = await Call(run, "person_needs", Lines(Line("publish", "program", "Allow the publish script")));
            asked = await Call(run, "program_request", request);
        });
        Assert.False(listed.Error, listed.Text);
        Assert.Contains("trial run", listed.Text);
        Assert.False(asked.Error, asked.Text);
        var ask = Assert.Single(r.F.Svc.Store.PendingAsks(r.F.TeamId));
        var task = Assert.Single(r.F.Svc.Store.Tasks(r.F.TeamId));
        Assert.False(task.Allowed);
        Assert.Empty(r.F.Svc.Store.Runs(task.Id));

        // The list does not name it, so the core adds it; once the Manager names it, it is that line.
        var row = Rig.Of(await r.Outlook(), d);
        var added = LineOf(row, $"approval-{ask.Id}");
        Assert.Equal(("program", "waiting", "approval", ask.Id), (added["kind"]!.GetValue<string>(), added["state"]!.GetValue<string>(),
            added["ask"]!["kind"]!.GetValue<string>(), added["ask"]!["id"]!.GetValue<long>()));

        var named = await r.Needs(Lines(Line("publish", "program", "Allow the publish script", $"ask:{ask.Id}")), d);
        Assert.False(named.Error, named.Text);
        Assert.Contains("carry on with every card that is not held", named.Text);
        Assert.Equal(["publish"], Keys(Rig.Of(await r.Outlook(), d)));
        Assert.Empty(r.F.Svc.Store.Runs(task.Id));
    }

    [Fact]
    public async Task ARequestOfAnotherTeamOrDeliverable_IsRefused_AndOneOfNoDeliverableIsNot()
    {
        await using var r = await Rig.Make();
        var d = await r.Run(_ => Task.CompletedTask);
        var other = await r.Run(_ => Task.CompletedTask);
        var beta = await r.Engine.CreateTeamAsync("Beta", ct: Ct);
        var theirs = r.HostAsk(d, "theirs.example", team: beta);
        var elsewhere = r.HostAsk(other, "elsewhere.example");
        var gateway = r.HostAsk(null, "gateway.example");
        foreach (var id in new[] { theirs, elsewhere, 999_999L })
        {
            var refused = await r.Needs(Lines(Line("a", "host", "Allow a host", $"host:{id}")), d);
            Assert.True(refused.Error, refused.Text);
            Assert.Contains("no request of this team in this deliverable", refused.Text);
        }
        Assert.False(Rig.Of(await r.Outlook(), d)["listed"]!.GetValue<bool>());
        var ok = await r.Needs(Lines(Line("a", "host", "Allow a host", $"network:{gateway}")), d);
        Assert.False(ok.Error, ok.Text);
        var outlook = await r.Outlook();
        Assert.Equal("waiting", LineOf(Rig.Of(outlook, d), "a")["state"]!.GetValue<string>());
        // Named by a line, so not also among the team's other asks.
        Assert.Empty(outlook["teams"]!.AsArray().Single(t => t!["team"]!.GetValue<string>() == "Alpha")!["other"]!.AsArray());
    }

    // ------------------------------------------------------------------ the states and the route

    [Fact]
    public async Task TheRoute_NamesEveryField_AndReadsEachStateFromTheRequest()
    {
        await using var r = await Rig.Make();
        long card = 0, allowed = 0, denied = 0, waits = 0;
        var d = await r.Run(async run =>
        {
            card = r.Board.AddCard("Alpha", null, null, "The load test", "", "queued", Lanes.Todo, run.Deliverable).Id;
            allowed = r.HostAsk(run.Deliverable, "allowed.example", "allowed");
            denied = r.HostAsk(run.Deliverable, "denied.example", "denied");
            waits = r.HostAsk(run.Deliverable, "waits.example");
            var set = await Call(run, "person_needs", Lines(
                Line("allowed", "host", "Allow one host", $"host:{allowed}"),
                Line("denied", "host", "Allow another host", $"host:{denied}"),
                new { key = "load-test", kind = "program", what = "Allow the load test", when = "probably this evening", cards = new[] { card } },
                new { key = "merged", kind = "merge", what = "Merge the pull request", done = true },
                Line("waits", "host", "Allow the third host", $"host:{waits}")));
            Assert.False(set.Error, set.Text);
        });

        var outlook = await r.Outlook();
        Assert.Equal(["at", "waiting", "expected", "unlisted", "teams"], outlook.Select(kv => kv.Key));
        Assert.Equal((1, 1, 0), (outlook["waiting"]!.GetValue<int>(), outlook["expected"]!.GetValue<int>(), outlook["unlisted"]!.GetValue<int>()));
        var team = Assert.Single(outlook["teams"]!.AsArray())!.AsObject();
        Assert.Equal(["teamId", "team", "deliverables", "other"], team.Select(kv => kv.Key));
        Assert.True(Guid.TryParse(team["teamId"]!.GetValue<string>(), out _));
        var row = Rig.Of(outlook, d);
        Assert.Equal(["deliverable", "title", "item", "listed", "updatedAt", "lines"], row.Select(kv => kv.Key));
        Assert.Equal(("go", true), (row["title"]!.GetValue<string>(), row["listed"]!.GetValue<bool>()));
        Assert.Null(row["item"]);
        Assert.Equal(["waits", "load-test", "allowed", "denied", "merged"], Keys(row)); // waiting, expected, answered
        Assert.Equal(["key", "kind", "what", "when", "state", "ask", "since", "cards"], LineOf(row, "waits").Select(kv => kv.Key));
        Assert.Equal(["waiting", "expected", "allowed", "declined", "done"], row["lines"]!.AsArray().Select(l => l!["state"]!.GetValue<string>()));
        Assert.Equal(waits, LineOf(row, "waits")["ask"]!["id"]!.GetValue<long>());
        Assert.Equal("network", LineOf(row, "waits")["ask"]!["kind"]!.GetValue<string>());
        Assert.NotNull(LineOf(row, "waits")["since"]);
        var load = LineOf(row, "load-test");
        Assert.Null(load["ask"]);
        Assert.Null(load["since"]);
        var held = Assert.Single(load["cards"]!.AsArray())!.AsObject();
        Assert.Equal(["card", "title"], held.Select(kv => kv.Key));
        Assert.Equal("The load test", held["title"]!.GetValue<string>());

        // One team, by its uid, is the same; the list written again replaces the former one.
        Assert.Single((await r.Rpc("needs.outlook", new { teamId = team["teamId"]!.GetValue<string>() }))["teams"]!.AsArray());
        var none = await r.Needs(Lines(), d);
        Assert.Contains("nothing is needed", none.Text);
        var after = Rig.Of(await r.Outlook(), d);
        Assert.True(after["listed"]!.GetValue<bool>());
        Assert.Equal([$"network-{waits}"], Keys(after)); // what waits is never missing
    }

    [Fact]
    public async Task ARequestAskedAgainUnderANewNumber_LeavesTheOldLineDeclined_AndAddsTheNewOne()
    {
        await using var r = await Rig.Make();
        long first = 0;
        var d = await r.Run(async run =>
        {
            first = r.HostAsk(run.Deliverable, "again.example");
            await Call(run, "person_needs", Lines(Line("host", "host", "Allow the host", $"host:{first}")));
        });
        r.Insert("UPDATE network_asks SET state = 'closed' WHERE id = $id;", ("$id", first));
        var second = r.HostAsk(d, "again.example");
        var row = Rig.Of(await r.Outlook(), d);
        Assert.Equal([$"network-{second}", "host"], Keys(row));
        Assert.Equal("declined", LineOf(row, "host")["state"]!.GetValue<string>());
        // The list may still name the old number when it is written again.
        var again = await r.Needs(Lines(Line("host", "host", "Allow the host", $"host:{first}")), d);
        Assert.False(again.Error, again.Text);
    }

    [Fact]
    public async Task TwoDeliverables_EachHasItsOwn_AndAnEndedOneLeavesItsAsksAmongTheOthers()
    {
        await using var r = await Rig.Make();
        var a = await r.Run(async run => await Call(run, "person_needs", Lines(Line("a-line"))));
        var b = await r.Run(async run => await Call(run, "needs_decision", new { summary = "Which database?" }));
        var both = await r.Outlook();
        Assert.Equal(["a-line"], Keys(Rig.Of(both, a)));
        Assert.False(Rig.Of(both, b)["listed"]!.GetValue<bool>());
        Assert.Equal(1, both["unlisted"]!.GetValue<int>());
        var question = Assert.Single(Rig.Of(both, b)["lines"]!.AsArray())!.AsObject();
        Assert.Equal(("decision", "Which database?", "waiting", "question"), (question["kind"]!.GetValue<string>(), question["what"]!.GetValue<string>(),
            question["state"]!.GetValue<string>(), question["ask"]!["kind"]!.GetValue<string>()));
        Assert.Equal(IdentKind.Message, Ident.Read(question["ask"]!["id"]!.GetValue<string>())!.Kind);

        var waits = r.HostAsk(a, "left.example");
        await r.Rpc("bus.closeDeliverable", new { teamId = r.F.TeamId, deliverable = a });
        await r.Quiet();
        var after = await r.Outlook();
        var team = after["teams"]!.AsArray().Single()!;
        Assert.DoesNotContain(team["deliverables"]!.AsArray(), x => Ident.Read(x!["deliverable"]!.GetValue<string>())!.Number == a);
        Assert.Equal($"network-{waits}", Assert.Single(team["other"]!.AsArray())!["key"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ the bell

    [Fact]
    public async Task TheBell_FoldsAListedDeliverablesAsks_IntoOneEntry_ThatComesBackOnlyForANewRequest()
    {
        await using var r = await Rig.Make();
        long first = 0, second = 0;
        var d = await r.Run(run =>
        {
            first = r.HostAsk(run.Deliverable, "first.example");
            second = r.HostAsk(run.Deliverable, "second.example");
            return Task.CompletedTask;
        });

        // Without a list: an entry per ask.
        var (before, hosts) = await r.Bell("host");
        Assert.Equal((2, 2), (before, hosts.Count));
        Assert.False(hosts[0].ContainsKey("asks"));

        await r.Needs(Lines(Line("one", "host", "Allow the first host", $"host:{first}"), Line("later", "merge", "Merge the pull request")), d);
        var (counted, entries) = await r.Bell("approval-list");
        var entry = Assert.Single(entries);
        Assert.Equal(1, counted);
        Assert.Empty((await r.Bell("host")).Alerts);
        Assert.Equal(("2 answers needed: go", 2, 1, false), (entry["title"]!.GetValue<string>(), entry["waiting"]!.GetValue<int>(),
            entry["expected"]!.GetValue<int>(), entry["info"]!.GetValue<bool>()));
        Assert.Equal(d, Ident.Read(entry["deliverable"]!.GetValue<string>())!.Number);
        Assert.Equal($"{r.F.TeamId}/{d}", entry["id"]!.GetValue<string>());
        Assert.Equal([first.ToString(), second.ToString()], entry["asks"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()).Order());

        var text = await r.NeedsYouTool();
        Assert.Contains("[approval-list] 2 answers needed: go", text);
        Assert.Contains($"- [host] first.example | request: {first}", text);
        Assert.Contains($"- [host] second.example | request: {second}", text);

        // Dismissed, it stays away through a reworded line and an answered ask; a new request brings it back.
        await r.Dismiss(entry);
        Assert.Equal((0, 0), ((await r.Bell("approval-list")).NeedsYou, (await r.Bell("approval-list")).Alerts.Count));
        await r.Needs(Lines(Line("one", "host", "Allow that first host", $"host:{first}")), d);
        r.Insert("UPDATE network_asks SET state = 'allowed' WHERE id = $id;", ("$id", first));
        Assert.Empty((await r.Bell("approval-list")).Alerts);
        r.HostAsk(d, "third.example");
        var (again, back) = await r.Bell("approval-list");
        Assert.Equal((1, "2 answers needed: go"), (again, Assert.Single(back)["title"]!.GetValue<string>()));
    }

    [Fact]
    public async Task WithOnlyExpectedLines_TheEntryIsQuiet_AndAnEmptyListHasNone()
    {
        await using var r = await Rig.Make();
        var d = await r.Run(async run => await Call(run, "person_needs", Lines(Line("later", "merge", "Merge the pull request"))));
        var (counted, entries) = await r.Bell("approval-list");
        var quiet = Assert.Single(entries);
        Assert.Equal((0, true, 0), (counted, quiet["info"]!.GetValue<bool>(), quiet["waiting"]!.GetValue<int>()));
        Assert.Equal(1, (await r.Rpc("app.overview"))["notifications"]!.GetValue<int>());
        Assert.Null((await r.Rpc("app.overview"))["newest"]);

        await r.Dismiss(quiet);
        Assert.Empty((await r.Bell("approval-list")).Alerts);
        await r.Needs(Lines(), d);
        Assert.Empty((await r.Bell("approval-list")).Alerts);
    }

    [Fact]
    public async Task PlanningACard_SaysToListTheNeeds_UntilThereIsAList()
    {
        await using var r = await Rig.Make();
        (string Text, bool Error) before = default, after = default;
        await r.Run(async run =>
        {
            before = await Call(run, "board", new { action = "plan", title = "One" });
            await Call(run, "person_needs", Lines());
            after = await Call(run, "board", new { action = "plan", title = "Two" });
        });
        Assert.Contains("with person_needs", before.Text);
        Assert.False(after.Error, after.Text);
        Assert.DoesNotContain("person_needs", after.Text);
    }

    [Fact]
    public async Task AManagerBlockedOnThePerson_IsALine_AnsweredByItsDeliverable()
    {
        await using var r = await Rig.Make();
        var d = await r.Run(async run => await Call(run, "blocked", new { reason = "Merge the pull request.", sentence = "Merge the pull request." }));
        r.Clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await r.Engine.CheckStallsAsync(r.Clock.GetUtcNow(), Ct);
        var line = Assert.Single(Rig.Of(await r.Outlook(), d)["lines"]!.AsArray())!.AsObject();
        Assert.Equal(("other", "blocked"), (line["kind"]!.GetValue<string>(), line["ask"]!["kind"]!.GetValue<string>()));
        Assert.Equal(d, Ident.Read(line["ask"]!["id"]!.GetValue<string>())!.Number);

        // With a list, the blocked report is inside the deliverable's one entry.
        Assert.Single((await r.Bell("blocked")).Alerts);
        await r.Needs(Lines(), d);
        Assert.Empty((await r.Bell("blocked")).Alerts);
        var (counted, entries) = await r.Bell("approval-list");
        Assert.Equal((1, "blocked"), (counted, Assert.Single(Assert.Single(entries)["asks"]!.AsArray())!["kind"]!.GetValue<string>()));
    }
}
