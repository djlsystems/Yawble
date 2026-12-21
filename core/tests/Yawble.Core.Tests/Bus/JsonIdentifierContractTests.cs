using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Yawble.Core.Tests.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The identifier contract (2.4): an identifier on the wire is a string, never a JSON integer. This walks the JSON of
/// the route answers a test fixture can produce, of the bus tools' answers that are JSON, and of the org summary, and
/// fails on any JSON integer named id, *Id, teamId, deliverable, seq or run unless it is on the reviewed allowlist
/// (a count, size or time that merely has such a name), each with its reason. Integers that are still emitted today
/// are listed in <see cref="KnownGaps"/>, each named; a gap that no longer occurs fails too, so the list shrinks as
/// the identifiers are converted and never keeps a stale entry.
/// </summary>
public class JsonIdentifierContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Integer properties whose name looks like an identifier but is not one, as "source:name" (source "*" is any),
    /// with why: a row with no identifier kind, or a window screen that passes the number back. An entry that no longer
    /// occurs fails the walk. Add an entry only with a reason a reviewer accepts.
    /// </summary>
    private static readonly Dictionary<string, string> Allowlist = new(StringComparer.Ordinal)
    {
        // Rows with no identifier kind (the six kinds are card, deliverable, bus run, message, host task run, script run):
        // a local row number the window (and an older Cloud Link caller) passes back to the core as it is.
        ["route monitor.snapshot:id"] = "a member's number; a member has no identifier kind",
        ["route members.get:id"] = "a member's number; a member has no identifier kind",
        ["route policy.getMember:memberId"] = "a member's number; a member has no identifier kind",
        ["route backlog.item:id"] = "a backlog item's number; its label is B and the number",
        ["route backlog.list:id"] = "a backlog item's number; its label is B and the number",
        ["route board.card:id"] = "a card's trail line number; a trail line has no identifier kind",
        ["route integrations.checklist:id"] = "an integration rule's number; a rule has no identifier kind",
        ["route integrations.list:id"] = "an integration rule's number; a rule has no identifier kind",
        ["route tasks.asks:id"] = "a host task ask's number; an ask has no identifier kind",
        ["route tasks.list:id"] = "a host task's number; a task is named by its name within a team",
        ["route tasks.list:pendingAskId"] = "a host task ask's number; an ask has no identifier kind",
    };

    /// <summary>Integers that are identifiers and still go out: none; a gap is a conversion to do, an allowlist entry a reviewed decision.</summary>
    private static readonly Dictionary<string, string> KnownGaps = new(StringComparer.Ordinal);
    private static bool LooksLikeIdentifier(string name) =>
        name is "id" or "deliverable" or "seq" or "run" || (name.Length > 2 && name.EndsWith("Id", StringComparison.Ordinal));

    private static bool IsInteger(JsonNode? n) =>
        n is JsonValue v && (v.TryGetValue<long>(out _) || v.TryGetValue<int>(out _)) && !v.TryGetValue<string>(out _);

    private static void Walk(JsonNode? node, string source, SortedSet<string> found)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (name, child) in o)
                {
                    if (LooksLikeIdentifier(name) && IsInteger(child)) found.Add(source + ":" + name);
                    Walk(child, source, found);
                }
                break;
            case JsonArray a:
                foreach (var child in a) Walk(child, source, found);
                break;
        }
    }

    private static void WalkText(string text, string source, SortedSet<string> found)
    {
        var t = text.TrimStart();
        if (t.Length == 0 || (t[0] != '{' && t[0] != '[')) return;
        try { Walk(JsonNode.Parse(t), source, found); }
        catch (JsonException) { /* prose that starts with a bracket */ }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusStore Store { get; private set; } = null!;
        public BoardStore Board { get; private set; } = null!;
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public Yawble.Core.Integrations.IntegrationService Integrations { get; private set; } = null!;
        public UiRpc Ui { get; private set; } = null!;
        public AppEvents Events { get; } = new();
        public Yawble.Core.Concierge.ConciergeService Concierge { get; private set; } = null!;
        public TaskFixture Tasks { get; private set; } = null!;

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Store = new BusStore(rig.Db.ConnectionString, rig.Clock);
            rig.Engine = new BusEngine(rig.Store, new ScriptedRunner(), new BusOptions { IdleOffer = false });
            rig.Board = new BoardStore(rig.Db.ConnectionString, rig.Clock);
            rig.Engine.Board = new BoardService(rig.Board, rig.Engine);
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            var terminals = new TerminalHub(rig.Events);
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384,
                skills: new Yawble.Core.Skills.SkillCatalog(rig.Db.ConnectionString));
            rig.Ui = ui;
            rig.Concierge = new Yawble.Core.Concierge.ConciergeService(new Yawble.Core.Concierge.ConciergeStore(rig.Db.ConnectionString), rig.Engine,
                (_, _) => throw new InvalidOperationException("no turn runs here"), new Yawble.Core.Launch.RunRegistry(), rig.Events,
                (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult("claude"), agentResolver: null);
            rig.Integrations = new Yawble.Core.Integrations.IntegrationService(rig.Db.ConnectionString, rig.Engine);
            // Host tasks over a fixture of their own (a stand-in program, no real system program); an integrations row for gh with a path that exists.
            rig.Tasks = new TaskFixture();
            rig.Integrations.HostTasks = new Yawble.Core.Tasks.HostTaskRpc(rig.Tasks.Svc, _ => ["main"], teamId => rig.Engine.KeysOfTeam(teamId));
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(rig.Db.ConnectionString))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO integrations (kind, name, path, created_at, updated_at) VALUES ('cli', 'gh', $p, '2026-01-01', '2026-01-01');";
                cmd.Parameters.AddWithValue("$p", Environment.ProcessPath!);
                cmd.ExecuteNonQuery();
            }
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui, board: rig.Engine.Board, integrations: rig.Integrations, concierge: rig.Concierge);
            return rig;
        }

        public long Tell(string member, string text)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var payload = new JsonObject { ["text"] = text };
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + "Alpha/" + member, payload.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        public void Say(long deliverable, string type, string source, object payload)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var last = Store.Deliverable(deliverable)[^1].Seq;
            Store.Append(new NewMessage(type, JsonSerializer.Serialize(payload), source, last));
        }

        public async ValueTask DisposeAsync()
        {
            Tasks.Dispose();
            await Integrations.DisposeAsync();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    /// <summary>
    /// The host-run reads the host runs indicator and the kanban chip use, over a running run and a request joined to it:
    /// tasks.run, tasks.runNow (the run now call) and app.overview's hostTasks[] carry exactly these field names, and each
    /// run id is the string identifier (KEY-T number). hostTasks[].waitsFor is the one run number still sent as a JSON integer.
    /// </summary>
    [Fact]
    public async Task TheHostRunReads_NameTheirRunsAsStrings_UnderTheirCurrentFieldNames()
    {
        await using var rig = await Rig.CreateAsync();
        using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);
        rig.Engine.Integrations = rig.Integrations;
        var key = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Key;
        var task = await rig.Tasks.SaveAsync(rig.Tasks.Def("test-ref"));
        var store = rig.Tasks.Svc.Store;
        var running = store.InsertRun(task, rig.Tasks.Repo, null, "Alpha/Ada", "abc123", "dh", "fh", "stand-in", null, null, 0, 0, null);
        var joined = store.InsertQueued(task, rig.Tasks.Repo, null, "Alpha/Manager", "abc123", "dh", "fh", "stand-in", null, running, 0, 0);
        Assert.True(store.SetCovered(joined, running, Yawble.Core.Tasks.CoverRelations.Same, null, null));

        // app.overview: hostTasks[] of the running run and the joined one.
        var overview = (await rig.Rpc.DispatchAsync("app.overview", null, Ct))!.AsObject();
        var rows = overview["hostTasks"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
            foreach (var field in new[] { "task", "team", "teamId", "runId", "startedAt", "script", "state", "values", "requestedBy", "member", "deliverable", "waitsFor", "coveredBy", "coverNote" })
                Assert.True(row.ContainsKey(field), "hostTasks[] has no " + field);
        var first = rows.Single(r => r["state"]!.GetValue<string>() == "running");
        var second = rows.Single(r => r["state"]!.GetValue<string>() == "queued");
        Assert.Equal($"{key}-T{running}", first["runId"]!.GetValue<string>());
        Assert.Equal($"{key}-T{joined}", second["runId"]!.GetValue<string>());
        Assert.Null(first["coveredBy"]);
        var by = second["coveredBy"]!.AsObject();
        Assert.Equal(["runId", "relation", "commit", "coveringCommit"], by.Select(kv => kv.Key).ToArray());
        Assert.Equal($"{key}-T{running}", by["runId"]!.GetValue<string>());
        Assert.Equal("same", by["relation"]!.GetValue<string>());
        Assert.True(second.ContainsKey("waitsFor"));

        // tasks.run: the live view of a run, named by its string identifier.
        var view = (await rig.Rpc.DispatchAsync("tasks.run", new JsonObject { ["runId"] = joined }, Ct))!.AsObject();
        Assert.Equal($"{key}-T{joined}", view["runId"]!.GetValue<string>());
        Assert.Equal($"{key}-T{running}", view["coveredBy"]!["runId"]!.GetValue<string>());
        Assert.Equal("queued", view["state"]!.GetValue<string>());

        // tasks.runNow: the answer's fields; a run id, when it names one, is the string form too.
        var now = (await rig.Rpc.DispatchAsync("tasks.runNow", new JsonObject { ["teamId"] = 1, ["name"] = "test-ref" }, Ct))!.AsObject();
        foreach (var field in new[] { "kind", "text", "askId", "runId", "teamId" }) Assert.True(now.ContainsKey(field), "tasks.runNow has no " + field);
        Assert.IsType<string>(now["teamId"]!.GetValue<object>().ToString() is { } ? now["teamId"]!.GetValue<string>() : null); // the uid, not the integer
        if (now["runId"] is JsonValue id) Assert.True(id.TryGetValue<string>(out var shown) && shown.StartsWith(key + "-T", StringComparison.Ordinal), "runId " + id);
    }

    /// <summary>hostTasks.runReport takes the run's id as the string the wire shows ("KEY-T197") and answers it the same way.</summary>
    [Fact]
    public async Task HostTasksRunReport_TakesAndAnswersTheRunIdAsTheWireString()
    {
        await using var rig = await Rig.CreateAsync();
        using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);
        rig.Engine.Integrations = rig.Integrations;
        var key = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Key;
        var task = await rig.Tasks.SaveAsync(rig.Tasks.Def("test-ref"));
        var run = rig.Tasks.Svc.Store.InsertRun(task, rig.Tasks.Repo, null, "Alpha/Ada", "abc123", "dh", "fh", "stand-in", null, null, 0, 0, null);

        var report = (await rig.Rpc.DispatchAsync("hostTasks.runReport", new JsonObject { ["runId"] = $"{key}-T{run}" }, Ct))!.AsObject();
        Assert.Equal($"{key}-T{run}", report["runId"]!.GetValue<string>());
        Assert.Equal("test-ref", report["task"]!.GetValue<string>());
        Assert.Empty(report["steps"]!.AsArray());
    }

    /// <summary>The window sends a run's id as the string it was shown ("KEY-T197"); tasks.run, tasks.stop and tasks.cancel take it, and still a bare number.</summary>
    [Fact]
    public async Task TasksRunStopCancel_TakeTheRunIdAsTheStringTheWireSends()
    {
        await using var rig = await Rig.CreateAsync();
        using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);
        rig.Engine.Integrations = rig.Integrations;
        var key = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Key;
        var task = await rig.Tasks.SaveAsync(rig.Tasks.Def("test-ref"));
        var store = rig.Tasks.Svc.Store;
        var running = store.InsertRun(task, rig.Tasks.Repo, null, "Alpha/Ada", "abc123", "dh", "fh", "stand-in", null, null, 0, 0, null);
        var queued = store.InsertQueued(task, rig.Tasks.Repo, null, "Alpha/Ada", "abc123", "dh", "fh", "stand-in", null, running, 0, 0);

        foreach (var shown in new JsonNode[] { $"{key}-T{queued}", $"{key.ToLowerInvariant()}-t{queued}", queued.ToString(), queued })
        {
            var view = (await rig.Rpc.DispatchAsync("tasks.run", new JsonObject { ["runId"] = shown.DeepClone() }, Ct))!.AsObject();
            Assert.Equal($"{key}-T{queued}", view["runId"]!.GetValue<string>());
        }
        foreach (var bad in new[] { "garbage", "ZZZ-T" + queued, key + "-D" + queued, key + "-" + queued, "" })
            foreach (var route in new[] { "tasks.run", "tasks.stop", "tasks.cancel" })
            {
                var e = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => rig.Rpc.DispatchAsync(route, new JsonObject { ["runId"] = bad }, Ct));
                Assert.Equal("bad_params", e.Code);
            }

        var stop = (await rig.Rpc.DispatchAsync("tasks.stop", new JsonObject { ["runId"] = $"{key}-T{queued}" }, Ct))!.AsObject();
        Assert.True(stop.ContainsKey("stopped"));
        var queued2 = store.InsertQueued(task, rig.Tasks.Repo, null, "Alpha/Ada", "abc124", "dh", "fh", "stand-in", null, running, 0, 0);
        var cancel = (await rig.Rpc.DispatchAsync("tasks.cancel", new JsonObject { ["runId"] = $"{key}-T{queued2}" }, Ct))!.AsObject();
        Assert.True(cancel.ContainsKey("cancelled"));
        var cancelBare = (await rig.Rpc.DispatchAsync("tasks.cancel", new JsonObject { ["runId"] = queued2 }, Ct))!.AsObject();
        Assert.True(cancelBare.ContainsKey("cancelled"));
    }

    [Fact]
    public async Task NoRouteBusToolOrOrgSummaryAnswerHasAnIdentifierAsAJsonInteger_ExceptTheKnownGaps()
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var reached = new List<string>();
        var refused = new List<string>();

        // Route answers: the read routes of the screens, over a team with a member, an open, a done and a question.
        await using (var rig = await Rig.CreateAsync())
        {
            using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window); // the host-task routes are the person's
            var open = rig.Tell("Ada", "Fix the login bug");
            var done = rig.Tell("Ada", "Write the release notes");
            rig.Say(done, MessageTypes.DeliverableCompleted, "Alpha/Ada", new { delivered = "done" });
            var asking = rig.Tell("Ada", "Pick a colour");
            rig.Say(asking, MessageTypes.NeedsDecision, "Alpha/Ada", new { question = "dark or light?" });
            var item = rig.Board.AddItem("A spec", "## Why\nbecause", "Alpha");
            rig.Board.AddDispatch(item.Id, "Alpha", open, "you");
            await rig.Tasks.SaveAsync(rig.Tasks.Def());
            await rig.Tasks.Request();
            var tid = 1L; // the first team's integer id, still the form deliverables.list takes

            var calls = new (string Method, object? Args)[]
            {
                ("teams.list", null), ("teams.agents", new { team = "Alpha" }), ("teams.defaults", null), ("teams.keys", null),
                ("teams.hireList", new { team = "Alpha" }), ("teams.quiet", new { teamId = tid }), ("teams.repos", new { teamId = tid }),
                ("teams.drainStatus", new { teamId = tid }), ("teams.approvals", new { teamId = tid }), ("teams.bottleneck", new { teamId = tid }), ("teams.lessons", new { team = "Alpha" }),
                ("app.overview", null), ("app.needsYou", null), ("app.teamTiles", null), ("alerts.dismissed", null),
                ("bus.deliverables", new { teamId = tid }), ("bus.decisions", new { teamId = tid }), ("bus.oldDecisions", new { teamId = tid }), ("bus.usageHolds", null),
                ("deliverables.list", new { }), ("deliverables.list", new { teamId = tid }), ("deliverables.list", new { state = "all", retros = true }),
                ("deliverables.get", new { deliverable = open }), ("deliverables.get", new { deliverable = done }), ("deliverables.get", new { deliverable = asking }),
                ("members.get", new { memberId = 1 }), ("monitor.snapshot", null), ("monitor.messages", new { team = "Alpha" }),
                ("monitor.steps", new { team = "Alpha" }), ("roles.list", null), ("goals.list", null), ("triggers.list", new { teamId = tid }),
                ("stats.workSeries", null), ("runs.processes", null), ("runs.cloudPace", null), ("skills.list", null),
                ("policy.getGlobal", null), ("policy.getMember", new { memberId = 1 }), ("policy.teamFolders", new { teamId = tid }),
                ("policy.teamHosts", new { teamId = tid }), ("credentials.status", null), ("docs.list", new { team = "Alpha" }),
                // The board and the backlog, over a card, an item and a dispatch of it.
                ("board.list", null), ("board.list", new { cleared = true }), ("board.card", new { id = 1 }), ("backlog.list", null), ("backlog.item", new { id = item.Id }),
                // Integrations offered to the team, with a rule of its own; host tasks and their runs, asks and requests.
                ("integrations.enable", new { name = "gh", teamId = tid, on = true }),
                ("integrations.saveRule", new { name = "gh", teamId = tid, pattern = "gh pr view", decision = "allow" }),
                ("integrations.list", null), ("integrations.mcpList", null), ("integrations.apiList", null), ("integrations.emailList", null),
                ("integrations.asks", null), ("integrations.calls", null), ("integrations.taskRuns", null), ("integrations.checklist", new { name = "gh", teamId = tid }),
                ("tasks.list", new { teamId = tid }), ("tasks.runs", null), ("tasks.asks", null), ("tasks.run", new { runId = 1 }),
                ("app.needsYou", null), ("triggers.list", new { teamId = tid }),
            };
            foreach (var (method, args) in calls)
            {
                try
                {
                    var answer = await rig.Rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);
                    reached.Add(method);
                    Walk(answer, "route " + method, found);
                }
                catch (Exception e) when (e is RpcException or ArgumentException or InvalidOperationException or KeyNotFoundException or IOException)
                {
                    // A route this fixture cannot satisfy (it needs a git clone, a model, a folder): not walked.
                    refused.Add(method + ": " + e.GetType().Name + " " + e.Message);
                }
            }
        }
        Assert.True(reached.Distinct().Count() >= 15, "too few routes answered to trust the walk: " + string.Join(", ", reached.Distinct()));
        Assert.Contains("deliverables.list", reached);
        Assert.Contains("deliverables.get", reached);
        foreach (var m in new[] { "board.list", "board.card", "backlog.list", "backlog.item", "integrations.list", "integrations.mcpList", "integrations.apiList", "app.needsYou", "monitor.snapshot", "monitor.messages", "tasks.list", "tasks.runs", "tasks.asks", "triggers.list", "integrations.enable", "integrations.saveRule", "integrations.asks", "integrations.calls", "integrations.checklist" })
            Assert.True(reached.Contains(m), m + " was not reached. Refused:\n" + string.Join("\n", refused));

        // Bus tool answers: the tools whose answer is JSON, called from a real run.
        var toolAnswers = new List<(string Tool, string Text)>();
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            async Task<string> Call(string tool, object args)
            {
                var body = new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonSerializer.SerializeToNode(args) },
                };
                var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), ct);
                var text = JsonNode.Parse(reply.Json!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
                toolAnswers.Add((tool, text));
                return text;
            }
            var planned = await Call("board", new { action = "plan", title = "A card", body = "the card" });
            await Call("board", new { });
            await Call("board", new { action = "show", card = 1 });
            await Call("backlog", new { action = "add", title = "Follow up", body = "why", type = "Feature" });
            await Call("backlog", new { });
            await Call("status", new { });
            await Call("lease", new { action = "status" });
            await Call("deliverable_show", new { });
            await Call("deliverable_digest", new { });
            await Call("hiring", new { });
            await Call("repo", new { });
            await Call("skills_list", new { });
            await Call("scripts_list", new { });
            return RunResult.Ok;
        });
        using (var db = new TempDb())
        {
            await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            engine.Board = new BoardService(new BoardStore(db.ConnectionString), engine);
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Manager", "plan something", ct: Ct);
            await Wait.UntilAsync(() => toolAnswers.Any(a => a.Tool == "scripts_list"), "the Manager's tool calls");
        }
        Assert.True(toolAnswers.Count >= 10, "too few tool answers to trust the walk");
        foreach (var (tool, text) in toolAnswers) WalkText(text, "tool " + tool, found);

        // The org summary's snapshot shape, built over facts with a deliverable, a team and an ask.
        var now = Start.AddHours(2);
        var facts = new OrgSummaryFacts(
            new OrgComputer("PC", "pc", "1.0", "windows", Start, 1, 4, 0),
            [new OrgTeam("Alpha", false, false, [new OrgAgent("Ada", "developer", "running", false, "a card", Start)])],
            [new OrgDeliverable(7, "Alpha", "Fix it", "B001", "A spec", OrgSummary.Running, 1, 3, Start, now, "Ada")],
            [new OrgAsk("decision", "Alpha", "Dark or light?")],
            [new OrgProblem("bus", "Alpha", "Ada", now, "warning", "slow")]);
        Walk(OrgSummary.Build(facts, now), "org.summary", found);

        var offenders = found.Where(f => !Allowlist.ContainsKey(f) && !Allowlist.ContainsKey("*:" + f[(f.IndexOf(':') + 1)..])).ToList();
        var unlisted = offenders.Where(f => !KnownGaps.ContainsKey(f)).ToList();
        var stale = KnownGaps.Keys.Where(g => !found.Contains(g)).ToList();
        var staleAllowed = Allowlist.Keys.Where(k => !k.StartsWith("*:", StringComparison.Ordinal) && !found.Contains(k)).ToList();
        Assert.True(staleAllowed.Count == 0, "allowlist entries that no longer occur (remove them):\n" + string.Join("\n", staleAllowed));
        Assert.True(unlisted.Count == 0, "identifiers sent as JSON integers, neither allowlisted nor a known gap:\n" + string.Join("\n", unlisted));
        Assert.True(stale.Count == 0, "known gaps that no longer occur (remove them):\n" + string.Join("\n", stale));
    }

    /// <summary>The fields that name a team, deliverable, card, run or message: never a JSON integer on the wire.</summary>
    private static readonly HashSet<string> IdentifierFields = new(StringComparer.Ordinal)
    {
        "teamId", "deliverable", "deliverableId", "dispatchedDeliverable", "cardId", "card", "runId", "seq", "causationSeq", "decisionId", "failedSeq", "correlationId",
    };

    private static void WalkIdentifierFields(JsonNode? node, string source, SortedSet<string> found)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (name, child) in o)
                {
                    if (IdentifierFields.Contains(name) && IsInteger(child)) found.Add(source + ":" + name);
                    WalkIdentifierFields(child, source, found);
                }
                break;
            case JsonArray a:
                foreach (var child in a) WalkIdentifierFields(child, source, found);
                break;
        }
    }

    /// <summary>The routes every screen reads that the walk below must reach; a refusal of one of these fails the test.</summary>
    private static readonly string[] MustBeWalked =
    [
        "teams.list", "teams.agents", "app.overview", "app.needsYou", "bus.deliverables", "bus.decisions", "bus.oldDecisions", "deliverables.list", "deliverables.get",
        "skills.list", "members.get", "policy.teamHosts", "concierge.list", "concierge.get", "board.list", "board.card", "backlog.list", "integrations.asks",
        "integrations.taskRuns", "tasks.list", "tasks.runs", "tasks.run", "triggers.list", "teams.backgroundOps",
    ];

    /// <summary>
    /// Walks what the fixture can reach, over a seeded team, deliverable, card and run: every read route of the screens' areas
    /// (UiRpc.Routes, listed by name in the failure text with each one that was refused and why), concierge.list and .get, and
    /// the Board's, host tasks' and integrations' reads, and every event the calls published. Fails on an integer teamId,
    /// deliverable, cardId, card, runId, seq or causationSeq anywhere in an answer or an event.
    /// </summary>
    [Fact]
    public async Task EveryReadRouteAndPublishedEvent_NamesTeamsByUid_AndRowsByIdentifier_OverASeededTeamDeliverableCardAndRun()
    {
        await using var rig = await Rig.CreateAsync();
        using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);
        rig.Engine.Integrations = rig.Integrations;
        var events = new List<JsonObject>();
        using var subscription = rig.Events.Subscribe(e => { lock (events) events.Add(e); return Task.CompletedTask; });
        var keys = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single();
        var open = rig.Tell("Ada", "Fix the login bug");
        var done = rig.Tell("Ada", "Write the release notes");
        rig.Say(done, MessageTypes.DeliverableCompleted, "Alpha/Ada", new { delivered = "done" });
        var asking = rig.Tell("Ada", "Pick a colour");
        rig.Say(asking, MessageTypes.NeedsDecision, "Alpha/Ada", new { question = "dark or light?" });
        var item = rig.Board.AddItem("A spec", "## Why\nbecause", "Alpha");
        rig.Board.AddDispatch(item.Id, "Alpha", open, "you");
        var task = await rig.Tasks.SaveAsync(rig.Tasks.Def("test-ref"));
        var run = rig.Tasks.Svc.Store.InsertRun(task, rig.Tasks.Repo, null, "Alpha/Ada", "abc123", "dh", "fh", "stand-in", null, null, 0, 0, null);
        var team = (await rig.Engine.TeamsAsync(Ct)).Single().Id;
        new Yawble.Core.Concierge.ConciergeStore(rig.Db.ConnectionString).Create("chat-1", "Release", "claude", team);

        JsonObject Seed() => new()
        {
            ["teamId"] = keys.Uid, ["team"] = "Alpha", ["deliverable"] = $"{keys.Key}-D{open}", ["deliverableId"] = $"{keys.Key}-D{open}", ["cardId"] = $"{keys.Key}-1",
            ["runId"] = $"{keys.Key}-T{run}", ["seq"] = $"{keys.Key}-M{open}", ["memberId"] = 1, ["name"] = "test-ref",
        };
        var perRoute = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["board.card"] = new() { ["id"] = 1 }, ["backlog.item"] = new() { ["id"] = item.Id }, ["concierge.get"] = new() { ["id"] = "chat-1" },
        };
        var walked = new SortedSet<string>(StringComparer.Ordinal);
        var refused = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var methods = rig.Ui.Routes.Where(r => r.Kind != RouteKind.Change).Select(r => r.Method)
            .Concat(["concierge.list", "concierge.get", "board.list", "board.card", "backlog.list", "backlog.item", "integrations.list", "integrations.asks", "integrations.taskRuns",
                "integrations.calls", "tasks.list", "tasks.runs", "tasks.asks", "tasks.run"]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        foreach (var method in methods)
        {
            var args = Seed();
            if (perRoute.TryGetValue(method, out var extra)) foreach (var (k, v) in extra) args[k] = v?.DeepClone();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                var answer = await rig.Rpc.DispatchAsAsync(Yawble.Core.Provenance.Actor.Window, method, args, limit.Token);
                walked.Add(method);
                WalkIdentifierFields(answer, "answer " + method, found);
            }
            catch (Exception e) when (e is not OperationCanceledException || !Ct.IsCancellationRequested)
            {
                refused[method] = e.GetType().Name + ": " + e.Message.Split('\n')[0];
            }
        }
        List<JsonObject> published;
        lock (events) published = [.. events];
        foreach (var e in published) WalkIdentifierFields(e["data"], "event " + e["event"]!.GetValue<string>(), found);

        var report = "walked (" + walked.Count + "): " + string.Join(", ", walked) + "\nrefused (" + refused.Count + "):\n" + string.Join("\n", refused.Select(r => "  " + r.Key + " - " + r.Value))
            + "\nevents seen (" + published.Count + "): " + string.Join(", ", published.Select(e => e["event"]!.GetValue<string>()).Distinct());
        foreach (var must in MustBeWalked) Assert.True(walked.Contains(must), must + " was not walked.\n" + report);
        Assert.True(walked.Count >= 40, "too few routes walked to trust the contract.\n" + report);
        Assert.True(found.Count == 0, "integer identifiers on the wire:\n" + string.Join("\n", found) + "\n" + report);
    }

    /// <summary>
    /// The answers the fixture cannot reach through a route (they need a repository, a release checklist, a process keeper, the ask
    /// services): named as Wire names them, over shapes taken from the routes' own builders, with a team, deliverable, card and run.
    /// </summary>
    [Fact]
    public async Task TheAnswersTheFixtureCannotReach_NameTheirTeamsAndRowsThroughWire()
    {
        await using var rig = await Rig.CreateAsync();
        var keys = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single();
        var team = keys.TeamId;
        var wire = await Wire.ReadAsync(rig.Engine, Ct);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        JsonNode Of(string method, JsonNode answer)
        {
            Wire.Of(method, wire, answer);
            WalkIdentifierFields(answer, method, found);
            return answer;
        }

        var processes = Of("runs.processes", new JsonObject { ["at"] = "x", ["runs"] = new JsonArray(
            new JsonObject { ["teamId"] = team, ["team"] = "Alpha", ["member"] = "Ada", ["runId"] = 482L, ["processes"] = 2, ["memoryMb"] = 10.5 },
            new JsonObject { ["teamId"] = 0L, ["team"] = "Concierge", ["member"] = "x", ["runId"] = null, ["processes"] = 1, ["memoryMb"] = 1 }) });
        var first = processes["runs"]![0]!;
        Assert.Equal(keys.Uid, first["teamId"]!.GetValue<string>());
        Assert.Equal($"{keys.Key}-R482", first["runId"]!.GetValue<string>());
        Assert.Null(processes["runs"]![1]!["teamId"]);

        var checklists = Of("teams.releaseChecklists", new JsonArray(new JsonObject { ["teamId"] = team, ["team"] = "Alpha", ["platform"] = "windows", ["runId"] = 31L, ["askId"] = 4 }));
        Assert.Equal($"{keys.Key}-T31", checklists[0]!["runId"]!.GetValue<string>());
        Assert.Equal(keys.Uid, checklists[0]!["teamId"]!.GetValue<string>());

        var resolved = Of("git.commitsResolve", new JsonObject { ["max"] = 50, ["results"] = new JsonArray(new JsonObject { ["id"] = "abc1234", ["valid"] = true,
            ["matches"] = new JsonArray(new JsonObject { ["team"] = "Alpha", ["teamId"] = team, ["repo"] = "main", ["fullId"] = "abc", ["shortId"] = "abc1234", ["title"] = "t", ["pushed"] = true }) }) });
        Assert.Equal(keys.Uid, resolved["results"]![0]!["matches"]![0]!["teamId"]!.GetValue<string>());

        var hosts = Of("policy.teamHosts", new JsonObject { ["teamId"] = team, ["hosts"] = new JsonArray() });
        Assert.Equal(keys.Uid, hosts["teamId"]!.GetValue<string>());
        var member = Of("members.get", new JsonObject { ["id"] = 1, ["teamId"] = team, ["name"] = "Ada" });
        Assert.Equal(keys.Uid, member["teamId"]!.GetValue<string>());
        Assert.Equal(1, member["id"]!.GetValue<int>()); // a member has no identifier kind

        // The three ask lists: network.asks over the service's own row builder, tools.asks and folder.asks over their row shapes.
        var network = (JsonObject)Yawble.Core.Integrations.NetworkAskService.ToJson(new Yawble.Core.Integrations.NetworkAskRow(9, "2026-01-01T00:00:00Z", team, "Alpha", "Alpha/Ada", "example.com",
            "why", "GET", "/", 1, "2026-01-01T00:00:00Z", 77L, 12345L, "pending", null, null, null, null, null, 1, "c:3"));
        var networkRows = Of("network.asks", new JsonArray(network));
        Assert.Equal(keys.Uid, networkRows[0]!["teamId"]!.GetValue<string>());
        Assert.Equal($"{keys.Key}-D77", networkRows[0]!["deliverable"]!.GetValue<string>());
        Assert.Equal($"{keys.Key}-3", networkRows[0]!["card"]!.GetValue<string>());
        var toolRows = Of("tools.asks", new JsonArray(new JsonObject { ["id"] = 5, ["teamId"] = team, ["team"] = "Alpha", ["tool"] = "node", ["deliverable"] = 77L, ["causationSeq"] = 12345L }));
        Assert.Equal($"{keys.Key}-D77", toolRows[0]!["deliverable"]!.GetValue<string>());
        Assert.Equal($"{keys.Key}-M12345", toolRows[0]!["causationSeq"]!.GetValue<string>());
        var folderRows = Of("folder.asks", new JsonArray(new JsonObject { ["id"] = 6, ["teamId"] = team, ["team"] = "Alpha", ["memberId"] = 1, ["path"] = "C:/x", ["deliverable"] = 77L }));
        Assert.Equal(keys.Uid, folderRows[0]!["teamId"]!.GetValue<string>());
        Assert.Equal(6, folderRows[0]!["id"]!.GetValue<int>()); // an ask has no identifier kind

        // An integrations ask row and a bus Message carry the message a row answers as its identifier.
        var message = Of("bus.closeDeliverable", new JsonObject { ["teamId"] = team, ["seq"] = 40L, ["correlationId"] = 38L, ["causationSeq"] = 39L });
        Assert.Equal($"{keys.Key}-M39", message["causationSeq"]!.GetValue<string>());
        Assert.Equal($"{keys.Key}-D38", message["correlationId"]!.GetValue<string>());

        Assert.True(found.Count == 0, "integer identifiers left after Wire:\n" + string.Join("\n", found));
    }

    [Fact]
    public async Task TheDoctorsTeamList_CarriesEachTeamsUid_ForTheOpenDeliverablesFix()
    {
        await using var rig = await Rig.CreateAsync();
        var uid = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Uid;
        rig.Tell("Ada", "Fix the login bug");
        var hostTeams = new Yawble.Core.Ops.DoctorHostTeams(rig.Engine, rig.Db.ConnectionString);
        var teams = await hostTeams.ListAsync(Ct);
        Assert.Equal(uid, teams.Single().Uid);
        // The doctor's own check builds "open-deliverables:" + this uid (DoctorLastTests walks the fix id).
        Assert.DoesNotContain(teams, t => t.Uid.Length == 0);
    }

    [Fact]
    public async Task ACloudLinkCaller_StillPassingTheOldIntegers_GetsTheSameAnswerAsOneUsingNames()
    {
        await using var rig = await Rig.CreateAsync();
        var deliverable = rig.Tell("Ada", "Fix the login bug");
        var team = (await rig.Engine.TeamsAsync(Ct)).Single().Id;
        var uid = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Uid;
        using var viewer = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.CloudViewer("pat@example.com"));

        var old = await rig.Rpc.DispatchAsync("deliverables.get", new JsonObject { ["teamId"] = team, ["deliverable"] = deliverable }, Ct);
        var named = await rig.Rpc.DispatchAsync("deliverables.get", new JsonObject { ["teamId"] = uid, ["deliverable"] = deliverable.ToString() }, Ct);

        Assert.NotNull(old);
        Assert.Equal(named!.ToJsonString(), old!.ToJsonString());
    }

    [Fact]
    public void TheWalk_FlagsIdentifierIntegers_AndLeavesStringsAndOtherNamesAlone()
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        Walk(JsonNode.Parse("""{"id":5,"teamId":2,"items":[{"seq":1,"run":3,"deliverable":9}],"nested":{"ownerId":"A1","count":4,"valid":2,"width":12,"id2":1}}"""), "t", found);
        Assert.Equal(["t:deliverable", "t:id", "t:run", "t:seq", "t:teamId"], found.ToArray());
        found.Clear();
        WalkText("plain words { not json", "t", found);
        WalkText("""[{"id":1}]""", "t", found);
        Assert.Equal(["t:id"], found.ToArray());
    }
}
