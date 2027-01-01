using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Stats;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Teams;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// stats.workSeries for a team two computers hold: the keys of its work are the same on both after a real export and import, and
/// teams, rows and except let a caller count each piece once. Two databases, a shared fake clock, a fake git; no engine is started.
/// </summary>
public sealed partial class WorkSeriesSharedTeamTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] Kinds = ["deliverables", "runs", "scripts", "hosts"];

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-shared-work-").FullName;
    private readonly DeliverableExpiryTests.ManualClock _clock = new(Start);
    private readonly List<Computer> _computers = [];

    public void Dispose()
    {
        foreach (var c in _computers) c.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle");
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => Directory.CreateDirectory(destPath);
    }

    private static string? T(DateTimeOffset? at) => at?.ToString("O", CultureInfo.InvariantCulture);

    private sealed class Computer : IDisposable
    {
        private readonly TempDb _db = new();
        private readonly DeliverableExpiryTests.ManualClock _clock;
        private readonly RpcDispatcher _rpc;

        public Computer(string root, DeliverableExpiryTests.ManualClock clock)
        {
            Directory.CreateDirectory(root);
            _clock = clock;
            Store = new BusStore(_db.ConnectionString, clock) { AppDataRoot = root };
            Engine = new BusEngine(Store, new ScriptedRunner(), new BusOptions { IdleOffer = false }) { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
            var terminals = new TerminalHub(new AppEvents());
            var ui = new UiRpc(Engine, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(root, "data"), Path.Combine(root, "install"), root), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, Engine), terminals, 16_384);
            _rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        }

        public BusStore Store { get; }
        public BusEngine Engine { get; }

        public void Exec(string sql, params (string, object?)[] args) { using var c = Db.Open(_db.ConnectionString); c.Exec(sql, args); }

        public long Scalar(string sql, params (string, object?)[] args) { using var c = Db.Open(_db.ConnectionString); return c.ScalarLong(sql, args); }

        public string? Text(string sql, params (string, object?)[] args) { using var c = Db.Open(_db.ConnectionString); return c.ScalarString(sql, args); }

        public long TeamId(string team) => Scalar("SELECT id FROM teams WHERE name = $n;", ("$n", team));

        public string Uid(string team)
        {
            using var c = Db.Open(_db.ConnectionString);
            return TeamKeys.UidOf((byte[])c.Scalar("SELECT uid FROM teams WHERE name = $n;", ("$n", team))!).ToString("D");
        }

        /// <summary>The id here of the deliverable with this number in the team.</summary>
        public long Deliverable(string team, long number) =>
            Scalar("SELECT id FROM deliverable_heads WHERE team_id = $t AND number = $n;", ("$t", TeamId(team)), ("$n", number));

        public long NumberOf(long deliverable) => Scalar("SELECT number FROM deliverable_heads WHERE id = $d;", ("$d", deliverable));

        public long Tell(string team, string member)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/" + member, """{"text":"do it"}""", MessageTypes.PersonSource, null)).Seq;
        }

        public void Say(long deliverable, string type, string source, string payload = "{}")
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            Store.Append(new NewMessage(type, payload, source, Store.Deliverable(deliverable)[^1].Seq));
        }

        public void Run(string team, string member, long deliverable, DateTimeOffset start, DateTimeOffset? end)
        {
            Exec("""
                INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at)
                VALUES ((SELECT id FROM members WHERE team_id = $t AND name = $m), 0, $d, $d, 1, $s, $a, $a, $e);
                """, ("$t", TeamId(team)), ("$m", member), ("$d", deliverable), ("$s", end is null ? "running" : "completed"), ("$a", T(start)), ("$e", T(end)));
            Exec("""
                INSERT INTO run_records (run_key, bus_run_id, team, member, cli, kind, backend, started_at, ended_at)
                VALUES ($k, (SELECT max(id) FROM runs), $t, $m, 'claude', 'headless', 'fake', $a, $e);
                """, ("$k", "r-" + Guid.NewGuid().ToString("N")), ("$t", team), ("$m", member), ("$a", T(start)), ("$e", T(end)));
        }

        public void Script(string team, string name)
        {
            Exec("INSERT INTO members (team_id, name, role, cli, instructions, created_at, kind) VALUES ($t, $n, 'member', 'claude', '', $a, 'script');", ("$t", TeamId(team)), ("$n", name), ("$a", T(_clock.Now)));
            Exec("INSERT INTO scripts (key, name, created_at, updated_at) VALUES ($k, $n, $a, $a);", ("$k", name.ToLowerInvariant()), ("$n", name), ("$a", T(_clock.Now)));
            Exec("INSERT INTO script_uses (script_id, team_id, member_id, created_at) VALUES ((SELECT max(id) FROM scripts), $t, (SELECT max(id) FROM members), $a);", ("$t", TeamId(team)), ("$a", T(_clock.Now)));
        }

        public void ScriptRun(string team, DateTimeOffset start, DateTimeOffset? end) =>
            Exec("INSERT INTO script_runs (use_id, started_by, status, test, started_at, ended_at) VALUES ((SELECT max(id) FROM script_uses WHERE team_id = $t), 'trigger:1', $s, 0, $a, $e);",
                ("$t", TeamId(team)), ("$s", end is null ? "running" : "succeeded"), ("$a", T(start)), ("$e", T(end)));

        public void HostRun(string team, DateTimeOffset start, DateTimeOffset? end, long? deliverable = null) =>
            Exec("INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, ended_at, state, deliverable) VALUES ($t, 'build', 'repo', $a, $e, $s, $d);",
                ("$t", TeamId(team)), ("$a", T(start)), ("$e", T(end)), ("$s", end is null ? "running" : "done"), ("$d", deliverable));

        /// <summary>stats.workSeries over November and December 2026 in UTC, by day, with these further parameters.</summary>
        public async Task<JsonObject> Series(string more = "{}")
        {
            var p = new JsonObject { ["from"] = "2026-11-01", ["to"] = "2026-12-31", ["tz"] = "UTC", ["bucket"] = "day" };
            foreach (var (k, v) in JsonNode.Parse(more)!.AsObject()) p[k] = v?.DeepClone();
            return (await _rpc.DispatchAsync("stats.workSeries", p, Ct))!.AsObject();
        }

        public async Task<JsonObject> Call(string method, string parameters = "{}") =>
            (await _rpc.DispatchAsync(method, JsonNode.Parse(parameters)!.AsObject(), Ct))!.AsObject();

        public async Task<JsonArray> List(string method, string parameters) =>
            (await _rpc.DispatchAsync(method, JsonNode.Parse(parameters)!.AsObject(), Ct))!.AsArray();

        public async Task<JsonObject> Rows(string team = "Alpha") =>
            Assert.Single((await Series($$"""{"rows":["{{Uid(team)}}"]}"""))["rows"]!.AsArray())!.AsObject();

        public void Dispose()
        {
            Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _db.Dispose();
        }
    }

    private Computer NewComputer(string name)
    {
        NoNetworkReach.Answer();
        var c = new Computer(Path.Combine(_dir, name), _clock);
        _computers.Add(c);
        return c;
    }

    /// <summary>A file of Alpha. It is archived meanwhile: an export waits for a host run of any other team to end, and one here is still going.</summary>
    private async Task<string> ExportAsync(Computer from)
    {
        var file = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".yawble-team");
        from.Exec("UPDATE teams SET archived_at = $a WHERE name = 'Alpha';", ("$a", T(_clock.Now)));
        await from.Engine.ExportTeamAsync(from.TeamId("Alpha"), file, Ct, ExportOptions.Everything);
        from.Exec("UPDATE teams SET archived_at = NULL WHERE name = 'Alpha';");
        return file;
    }

    /// <summary>
    /// Alpha on the first computer (Ada, Cy and the script Tidy): deliverable 1 completed, 2 expired and 3 open, with agent, script
    /// and host runs, one host run still going. The second computer has a team of its own, so every row gets another id there.
    /// </summary>
    private async Task<(Computer Old, Computer New)> SeededAsync(bool item = false)
    {
        var old = NewComputer("old");
        await old.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await old.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await old.Engine.AddMemberAsync("Alpha", "Cy", ct: Ct);
        var done = old.Tell("Alpha", "Ada");
        old.Say(done, MessageTypes.DeliverableCompleted, "Alpha/Ada", """{"delivered":"done"}""");
        var expired = old.Tell("Alpha", "Ada");
        _clock.Now = Start.AddDays(5);
        old.Say(expired, MessageTypes.DeliverableExpired, MessageTypes.HostSource, $$"""{"reason":"expired","endedAt":"{{T(Start.AddHours(1))}}"}""");
        var open = old.Tell("Alpha", "Cy");
        old.Run("Alpha", "Ada", done, Start.AddHours(1), Start.AddHours(2));
        old.Run("Alpha", "Ada", open, Start.AddHours(3), Start.AddHours(4));
        old.Run("Alpha", "Cy", open, Start.AddHours(3.5), Start.AddHours(5));
        old.Script("Alpha", "Tidy");
        old.ScriptRun("Alpha", Start.AddHours(6), Start.AddHours(7));
        old.ScriptRun("Alpha", Start.AddHours(8), Start.AddHours(8.5));
        old.HostRun("Alpha", Start.AddHours(1), Start.AddHours(2), done);
        old.HostRun("Alpha", Start.AddHours(9), null);
        if (item) old.Exec("INSERT INTO backlog_items (team_id, title, body, position, created_at, updated_at) VALUES ($t, 'An item', '', 1, $a, $a);", ("$t", old.TeamId("Alpha")), ("$a", T(_clock.Now)));

        var other = NewComputer("new");
        await other.Engine.CreateTeamAsync("Beta", ct: Ct);
        await other.Engine.AddMemberAsync("Beta", "Bob", ct: Ct);
        for (var i = 0; i < 3; i++) other.Run("Beta", "Bob", other.Tell("Beta", "Bob"), Start.AddHours(i), Start.AddHours(i + 2));
        other.Script("Beta", "Sweep");
        other.ScriptRun("Beta", Start.AddHours(1), Start.AddHours(2));
        other.HostRun("Beta", Start.AddHours(1), Start.AddHours(3));
        return (old, other);
    }

    private static List<string> Keys(JsonObject rows, string kind) => [.. rows[kind]!.AsArray().Select(r => r![0]!.GetValue<string>())];

    private static JsonNode? EndOf(JsonObject rows, string kind, string key) => rows[kind]!.AsArray().Single(r => r![0]!.GetValue<string>() == key)!.AsArray()[^1];

    private static string ExceptOf(JsonObject rows, params string[] kinds) =>
        new JsonObject
        {
            ["except"] = new JsonObject
            {
                [rows["team"]!.GetValue<string>()] = new JsonObject(kinds.Select(k => KeyValuePair.Create(k, (JsonNode?)new JsonArray([.. Keys(rows, k).Select(x => (JsonNode)x)])))),
            },
        }.ToJsonString();

    private static List<long> Ms(JsonObject series, string name) => [.. series["buckets"]!.AsArray().Select(b => b![name]!.GetValue<long>())];

    private static string Buckets(JsonObject series) => series["buckets"]!.ToJsonString();

    // ------------------------------------------------------------------ the keys

    [Fact]
    public async Task AfterAnImport_EveryPieceAndMember_HasTheSameKeyAndEnd()
    {
        var (old, other) = await SeededAsync();
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);

        var here = await old.Rows();
        var there = await other.Rows();

        var answer = await other.Series($$"""{"teams":true,"rows":["{{other.Uid("Alpha")}}"]}""");
        answer.Remove("buckets");
        TestContext.Current.TestOutputHelper?.WriteLine(answer.ToJsonString());

        Assert.NotEqual(old.Deliverable("Alpha", 1), other.Deliverable("Alpha", 1)); // the row ids did change
        Assert.Equal(here.ToJsonString(), there.ToJsonString());
        Assert.Equal([3, 3, 2, 2], Kinds.Select(k => Keys(here, k).Count));
        var keys = Kinds.SelectMany(k => Keys(here, k)).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, k => Assert.Matches("^[A-Za-z0-9_-]{16}$", k));
        // Two members, the same one in two of the three runs; the times are the runs' own.
        Assert.Equal(2, here["runs"]!.AsArray().Select(r => r![1]!.GetValue<string>()).Distinct().Count());
        Assert.Equal((Start.AddHours(1).ToUnixTimeMilliseconds(), Start.AddHours(2).ToUnixTimeMilliseconds()), (here["runs"]![0]![2]!.GetValue<long>(), here["runs"]![0]![3]!.GetValue<long>()));
        // An expired deliverable ended when it expired, not at its last activity; the open one and the going host run have no end.
        Assert.Equal(Start.AddDays(5).AddMinutes(1).ToUnixTimeMilliseconds(), here["deliverables"]![1]![1]!.GetValue<long>());
        Assert.Null(here["deliverables"]![2]![1]);
        Assert.Null(here["hosts"]![1]![1]);
        foreach (var word in new[] { "Alpha", "Ada", "Tidy", "build" }) Assert.DoesNotContain(word, here.ToJsonString());
    }

    [Fact]
    public async Task AfterAMoveThereAndBack_TheKeysAreTheSame_ThoughTheRunKeysAreNew()
    {
        var (old, other) = await SeededAsync();
        var before = (await old.Rows()).ToJsonString();
        var runKeys = old.Text("SELECT group_concat(run_key) FROM run_records;");
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        // The team leaves its run records behind, so the one that comes back gets new run keys.
        old.Exec("UPDATE host_task_runs SET state = 'done', ended_at = started_at WHERE ended_at IS NULL;");
        // Nobody read the instructions (no engine runs here), and a team with one waiting is not deleted.
        old.Exec("INSERT INTO cursors (subscriber, position) SELECT DISTINCT subscriber, (SELECT max(seq) FROM messages) FROM subscriptions WHERE true ON CONFLICT(subscriber) DO UPDATE SET position = excluded.position;");
        await old.Engine.DeleteTeamAsync("Alpha", Ct);
        await old.Engine.ImportTeamAsync(await ExportAsync(other), null, Ct);

        Assert.NotEqual(runKeys, old.Text("SELECT group_concat(r.run_key) FROM run_records r JOIN runs b ON b.id = r.bus_run_id WHERE b.team_id = $t;", ("$t", old.TeamId("Alpha"))));
        // The deleted team's deliverables are still in the log and shown for the team of the same name: each piece is listed once,
        // and leaving it out leaves out both.
        var back = await old.Rows();
        Assert.Equal(before, back.ToJsonString());
        Assert.Equal(6, old.Scalar("SELECT count(*) FROM deliverable_heads;"));
        var without = await old.Series(ExceptOf(back, Kinds));
        Assert.All(without["buckets"]!.AsArray(), b => Assert.Equal("""{"open":0,"completed":0,"closed":0}""", b!["deliverables"]!.ToJsonString()));
        foreach (var name in new[] { "agentMs", "scriptMs", "hostMs" }) Assert.All(Ms(without, name), ms => Assert.Equal(0, ms));
    }

    [Fact]
    public async Task LaterWorkInBothCopies_UnderTheSameNumber_HasDifferentKeys()
    {
        var (old, other) = await SeededAsync();
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        var shared = await old.Rows();
        var numbers = new List<string>();
        foreach (var c in new[] { old, other })
        {
            await c.Engine.AddMemberAsync("Alpha", "Eve", ct: Ct);
            var d = c.Tell("Alpha", "Eve");
            var at = _clock.Now;
            c.Run("Alpha", "Eve", d, at, at.AddMinutes(1));
            c.ScriptRun("Alpha", at, at.AddMinutes(1));
            c.HostRun("Alpha", at, at.AddMinutes(1));
            long Last(string table) => c.Scalar($"SELECT max(number) FROM {table} WHERE team_id = $t;", ("$t", c.TeamId("Alpha")));
            numbers.Add($"{c.NumberOf(d)} {Last("members")} {Last("script_runs")} {Last("host_task_runs")}");
        }
        Assert.Equal(numbers[0], numbers[1]); // both went on counting from the same numbers

        var (here, there) = (await old.Rows(), await other.Rows());
        foreach (var kind in Kinds)
            Assert.Equal(Keys(shared, kind).Order(), Keys(here, kind).Intersect(Keys(there, kind)).Order());
        Assert.NotEqual(here["runs"]!.AsArray()[^1]![1]!.GetValue<string>(), there["runs"]!.AsArray()[^1]![1]!.GetValue<string>());
    }

    [Fact]
    public async Task WorkOpenAtTheExport_ThatEndsInOneCopy_HasOneKey_AndAnEndOnlyThere()
    {
        var (old, other) = await SeededAsync();
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        other.Say(other.Deliverable("Alpha", 3), MessageTypes.DeliverableCompleted, "Alpha/Cy", """{"delivered":"done"}""");
        other.Exec("UPDATE host_task_runs SET state = 'done', ended_at = $e WHERE ended_at IS NULL;", ("$e", T(_clock.Now)));

        var (here, there) = (await old.Rows(), await other.Rows());
        foreach (var (kind, index) in new[] { ("deliverables", 2), ("hosts", 1) })
        {
            var key = Keys(here, kind)[index];
            Assert.Null(EndOf(here, kind, key));
            Assert.Equal(_clock.Now.ToUnixTimeMilliseconds(), EndOf(there, kind, key)!.GetValue<long>());
        }
    }

    [Fact]
    public async Task ADeliverableThatExpiresInTheOldCopy_AndIsCompletedInTheNew_HasTwoEnds_BothAfterTheMove()
    {
        var (old, other) = await SeededAsync();
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        var moved = _clock.Now;
        _clock.Advance(TimeSpan.FromDays(2));
        other.Say(other.Deliverable("Alpha", 3), MessageTypes.DeliverableCompleted, "Alpha/Cy");
        _clock.Advance(TimeSpan.FromDays(5));
        // The expiry says the last activity was before the move.
        old.Say(old.Deliverable("Alpha", 3), MessageTypes.DeliverableExpired, MessageTypes.HostSource, $$"""{"reason":"expired","endedAt":"{{T(moved.AddHours(-1))}}"}""");

        var (here, there) = (await old.Rows(), await other.Rows());
        var key = Keys(here, "deliverables")[2];
        var (expired, completed) = (EndOf(here, "deliverables", key)!.GetValue<long>(), EndOf(there, "deliverables", key)!.GetValue<long>());
        Assert.NotEqual(expired, completed);
        Assert.True(expired > moved.ToUnixTimeMilliseconds() && completed > moved.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task ATeamImportedAsACopy_SharesNoKeyWithTheOriginal()
    {
        var (old, _) = await SeededAsync();
        await old.Engine.ImportTeamAsync(await ExportAsync(old), "Alpha copy", Ct, asCopy: true);

        var (original, copy) = (await old.Rows(), await old.Rows("Alpha copy"));
        foreach (var kind in Kinds)
        {
            Assert.Equal(Keys(original, kind).Count, Keys(copy, kind).Count);
            Assert.Empty(Keys(original, kind).Intersect(Keys(copy, kind)));
        }
    }

    // ------------------------------------------------------------------ except

    [Fact]
    public async Task Except_WithEveryKeyOfATeam_GivesTheSeriesWithoutThatTeam()
    {
        var (old, other) = await SeededAsync();
        var beta = Buckets(await other.Series());
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        // Both at the same now as before: the clock has not moved.
        var all = await other.Series();
        Assert.NotEqual(beta, Buckets(all));

        // The keys come from the other computer, as the caller uses them.
        Assert.Equal(beta, Buckets(await other.Series(ExceptOf(await old.Rows(), Kinds))));
        // The deliverables and runs of another team, a uid and keys not known here: nothing is left out.
        Assert.Equal(Buckets(all), Buckets(await other.Series("""{"except":{"0193a000-0000-7000-8000-000000000001":{"runs":["abcdefghijklmnop"]},"not a uid":{"hosts":["x"]}}}""")));
        Assert.Equal(Buckets(all), Buckets(await other.Series($$$"""{"except":{"{{{other.Uid("Alpha")}}}":{"runs":["abcdefghijklmnop"],"scripts":null}} }""")));
    }

    [Fact]
    public async Task Except_WithPartOfTheKeys_LeavesOutExactlyThose()
    {
        var (old, _) = await SeededAsync();
        var rows = await old.Rows();
        var all = await old.Series();
        var day = Ms(all, "agentMs").FindIndex(ms => ms > 0);
        int Int(JsonObject s, string name) => s["buckets"]![day]![name]!.GetValue<int>();

        // The deliverables go, their runs stay.
        var noDeliverables = await old.Series(ExceptOf(rows, "deliverables"));
        Assert.All(noDeliverables["buckets"]!.AsArray(), b => Assert.Equal("""{"open":0,"completed":0,"closed":0}""", b!["deliverables"]!.ToJsonString()));
        foreach (var name in new[] { "agentMs", "busyMs", "scriptMs", "hostMs" }) Assert.Equal(Ms(all, name), Ms(noDeliverables, name));

        // One of the two overlapping runs goes: 1 h and 1.5 h over the same half hour, after an hour on its own.
        Assert.Equal((3.5 * 3_600_000, 3.0 * 3_600_000, 2, 2), (Ms(all, "agentMs")[day], Ms(all, "busyMs")[day], Int(all, "agents"), Int(all, "peakAgents")));
        var cys = Keys(rows, "runs")[2];
        var without = await old.Series($$$"""{"except":{"{{{old.Uid("Alpha").ToUpperInvariant()}}}":{"runs":["{{{cys}}}"]}} }""");
        Assert.Equal((2 * 3_600_000, 2 * 3_600_000, 1, 1), (Ms(without, "agentMs")[day], Ms(without, "busyMs")[day], Int(without, "agents"), Int(without, "peakAgents")));
        Assert.Equal(Ms(all, "scriptMs"), Ms(without, "scriptMs"));
        Assert.Equal(all["buckets"]!.AsArray().Select(b => b!["deliverables"]!.ToJsonString()), without["buckets"]!.AsArray().Select(b => b!["deliverables"]!.ToJsonString()));
    }

    // ------------------------------------------------------------------ teams

    [Fact]
    public async Task Teams_ListsEveryTeamWithWork_AndMarksOnlyAnArchivedTeamThatMovedAway()
    {
        var (_, pc) = await SeededAsync();
        await pc.Engine.CreateTeamAsync("Quiet", ct: Ct); // no work: not listed
        var uid = pc.Uid("Beta");
        var counted = Buckets(await pc.Series());
        async Task<JsonObject> Only() => Assert.Single((await pc.Series("""{"teams":true}"""))["teams"]!.AsArray())!.AsObject();

        Assert.Equal($$"""{"uid":"{{uid}}","movedAway":false,"arrived":null}""", (await Only()).ToJsonString());
        // Archived without a move: still counted, not moved.
        pc.Exec("UPDATE teams SET archived_at = $a WHERE name = 'Beta';", ("$a", T(_clock.Now)));
        pc.Engine.MovedAway = () => new Dictionary<string, MovedTo>();
        Assert.False((await Only())["movedAway"]!.GetValue<bool>());
        Assert.Equal(counted, Buckets(await pc.Series()));
        pc.Engine.MovedAway = () => new Dictionary<string, MovedTo> { [uid] = new("Another computer", null) };
        Assert.True((await Only())["movedAway"]!.GetValue<bool>());
        // The team came back: the record of the move is still there.
        pc.Exec("UPDATE teams SET archived_at = NULL WHERE name = 'Beta';");
        Assert.False((await Only())["movedAway"]!.GetValue<bool>());
        // A range with no work has no team.
        Assert.Empty((await pc.Series("""{"teams":true,"from":"2026-10-01","to":"2026-10-31"}"""))["teams"]!.AsArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Arrived_IsTheImportsTime_WhenTheTeamCameWithABacklogItem_ElseNull(bool item)
    {
        var (old, other) = await SeededAsync(item);
        var before = DateTimeOffset.UtcNow;
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);

        var team = (await other.Series("""{"teams":true}"""))["teams"]!.AsArray().Single(t => t!["uid"]!.GetValue<string>() == other.Uid("Alpha"))!;
        if (!item) { Assert.Null(team["arrived"]); return; }
        var arrived = DateTimeOffset.Parse(team["arrived"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        // The import runs on the engine's clock or the computer's: either way it is now, and never the time the item was made.
        Assert.True(arrived == _clock.Now || (arrived >= before && arrived <= DateTimeOffset.UtcNow), arrived.ToString("O", CultureInfo.InvariantCulture));
        Assert.EndsWith("Z", team["arrived"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ the parameters

    [Fact]
    public async Task WithoutTheParameters_OrWithNull_TheAnswerIsAsBefore()
    {
        var (old, _) = await SeededAsync();
        var plain = await old.Series();
        Assert.Equal(["buckets", "bucket", "tz", "end", "now"], plain.Select(p => p.Key));
        foreach (var same in new[] { """{"teams":null,"rows":null,"except":null}""", """{"teams":false}""", """{"except":{}}""" })
            Assert.Equal(plain.ToJsonString(), (await old.Series(same)).ToJsonString());
        // A uid not known here is passed over, and so is one that is no uid.
        Assert.Empty((await old.Series("""{"rows":["0193a000-0000-7000-8000-000000000001","Alpha"]}"""))["rows"]!.AsArray());
        // Only work that touches the range.
        var later = Assert.Single((await old.Series($$"""{"rows":["{{old.Uid("Alpha")}}"],"from":"2026-11-20","to":"2026-11-30"}"""))["rows"]!.AsArray())!.AsObject();
        Assert.Equal([1, 0, 0, 1], Kinds.Select(k => Keys(later, k).Count)); // the open deliverable and the host run still going
    }

    [Theory]
    [InlineData("""{"teams":"yes"}""", "teams")]
    [InlineData("""{"teams":1}""", "teams")]
    [InlineData("""{"rows":"uid"}""", "rows")]
    [InlineData("""{"rows":[1]}""", "rows")]
    [InlineData("""{"rows":[null]}""", "rows")]
    [InlineData("""{"rows":{}}""", "rows")]
    [InlineData("""{"except":[]}""", "except")]
    [InlineData("""{"except":"x"}""", "except")]
    [InlineData("""{"except":{"not a uid":[]}}""", "except")]
    [InlineData("""{"except":{"not a uid":{"runs":"k"}}}""", "except")]
    [InlineData("""{"except":{"not a uid":{"hosts":[true]}}}""", "except")]
    public async Task AWrongType_IsRefused_AndNamesTheParameter(string json, string name)
    {
        var pc = NewComputer("pc");
        var e = await Assert.ThrowsAsync<RpcException>(() => pc.Series(json));
        Assert.Equal("bad_params", e.Code);
        Assert.StartsWith(name, e.Message);
    }

    [Fact]
    public async Task MoreThanTheMostRows_GivesRowsTooMany_AndNoRows()
    {
        var (old, _) = await SeededAsync();
        const int have = 3 + 3 + 2 + 2; // the seed's deliverables, runs, script runs and host runs
        void Add(int count) => old.Exec("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < $c)
            INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, ended_at, state) SELECT $t, 'build', 'repo', $a, $a, 'done' FROM n;
            """, ("$c", count), ("$t", old.TeamId("Alpha")), ("$a", T(Start.AddHours(1))));
        var ask = $$"""{"rows":["{{old.Uid("Alpha")}}"]}""";

        Add(WorkSeriesAsk.MaxRows - have);
        var full = await old.Series(ask);
        Assert.Equal(WorkSeriesAsk.MaxRows, Kinds.Sum(k => Keys(full["rows"]![0]!.AsObject(), k).Count));
        Assert.False(full.ContainsKey("rowsTooMany"));

        Add(1);
        var over = await old.Series(ask);
        Assert.True(over["rowsTooMany"]!.GetValue<bool>());
        Assert.False(over.ContainsKey("rows"));
    }

    [Fact]
    public void TheSitesOwnRead_IsAcceptedUnsigned_WithTheNewParameters()
    {
        var p = new JsonObject { ["teams"] = true, ["rows"] = new JsonArray("a"), ["except"] = new JsonObject() };
        Assert.True(DeviceKeys.AlwaysUnsigned("stats.workSeries", CloudLink.HubSession, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("stats.workSeries", p, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("stats.workSeries", p, RemoteAccess.Full));
    }
}
