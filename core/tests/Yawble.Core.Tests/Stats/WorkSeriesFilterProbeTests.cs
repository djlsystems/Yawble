using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Stats;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Stats;

public class WorkSeriesFilterProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);
    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusStore Store { get; private set; } = null!;
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public Dictionary<string, long> Teams { get; } = [];

        public static async Task<Rig> CreateAsync(params string[] teams)
        {
            var rig = new Rig();
            rig.Store = new BusStore(rig.Db.ConnectionString, rig.Clock);
            rig.Engine = new BusEngine(rig.Store, new ScriptedRunner(), new BusOptions { IdleOffer = false });
            rig.Engine.Board = new BoardService(new BoardStore(rig.Db.ConnectionString, rig.Clock), rig.Engine);
            foreach (var spec in teams)
            {
                var parts = spec.Split(':');
                rig.Teams[parts[0]] = await rig.Engine.CreateTeamAsync(parts[0], ct: Ct);
                foreach (var member in parts.Skip(1)) await rig.Engine.AddMemberAsync(parts[0], member, ct: Ct);
            }
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            return rig;
        }

        public long Tell(string team, string member, string text, long? retroOf = null)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var payload = new JsonObject { ["text"] = text };
            if (retroOf is not null) payload["retroOf"] = retroOf;
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/" + member, payload.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        public void Say(long deliverable, string type, string source, object payload)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var last = Store.Deliverable(deliverable)[^1].Seq;
            Store.Append(new NewMessage(type, JsonSerializer.Serialize(payload), source, last));
        }

        public void Complete(long w, string by) => Say(w, MessageTypes.DeliverableCompleted, by, new { delivered = "done" });

        public void Close(long w) => Say(w, MessageTypes.DeliverableClosed, MessageTypes.PersonSource, new { reason = "not needed" });

        public void Expire(long w) =>
            Say(w, MessageTypes.DeliverableExpired, MessageTypes.HostSource, new { reason = "expired", detail = "no activity", endedAt = Clock.Now.ToString("O"), expiredAt = Clock.Now.ToString("O") });

        private void Sql(string sql, params (string, object?)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        private static string? T(DateTimeOffset? at) => at?.ToString("O", CultureInfo.InvariantCulture);

        public long MemberId(string team, string name) =>
            Scalar("SELECT m.id FROM members m JOIN teams t ON t.id = m.team_id WHERE t.name = $t AND m.name = $n;", ("$t", team), ("$n", name));

        /// <summary>A bus run of a member in a deliverable (runs), and, unless <paramref name="record"/> is false, the sandbox's run record for it.</summary>
        public long Run(string team, string member, long deliverable, DateTimeOffset start, DateTimeOffset? end, bool record = true)
        {
            Sql("""
                INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at)
                VALUES ($m, 0, $c, $c, 1, $s, $a, $a, $e);
                """, ("$m", MemberId(team, member)), ("$c", deliverable), ("$s", end is null ? "running" : "completed"), ("$a", T(start)), ("$e", T(end)));
            var id = Scalar("SELECT max(id) FROM runs;");
            if (record) Record(team, member, id, start, end);
            return id;
        }

        /// <summary>A sandbox's run record: a bus run's, or (busRun null) an interactive session's.</summary>
        public void Record(string team, string member, long? busRun, DateTimeOffset start, DateTimeOffset? end) =>
            Sql("""
                INSERT INTO run_records (run_key, bus_run_id, team, member, cli, kind, backend, started_at, ended_at)
                VALUES ($k, $b, $t, $m, 'claude', $kind, 'fake', $a, $e);
                """, ("$k", "r-" + Guid.NewGuid().ToString("N")), ("$b", busRun), ("$t", team), ("$m", member),
                ("$kind", busRun is null ? "interactive" : "headless"), ("$a", T(start)), ("$e", T(end)));

        /// <summary>A script used by a team: its member of kind script, the script and the use. Returns the use's id.</summary>
        public long Script(string team, string name)
        {
            var now = T(Clock.Now);
            Sql("INSERT INTO members (team_id, name, role, cli, instructions, created_at, kind) VALUES ($t, $n, 'member', 'claude', '', $a, 'script');",
                ("$t", Teams[team]), ("$n", name), ("$a", now));
            Sql("INSERT INTO scripts (key, name, created_at, updated_at) VALUES ($k, $n, $a, $a);", ("$k", name.ToLowerInvariant()), ("$n", name), ("$a", now));
            Sql("INSERT INTO script_uses (script_id, team_id, member_id, created_at) VALUES ((SELECT max(id) FROM scripts), $t, $m, $a);",
                ("$t", Teams[team]), ("$m", MemberId(team, name)), ("$a", now));
            return Scalar("SELECT max(id) FROM script_uses;");
        }

        public void ScriptRun(long use, string startedBy, DateTimeOffset start, DateTimeOffset? end, bool test = false, string? status = null) =>
            Sql("""
                INSERT INTO script_runs (use_id, started_by, status, test, started_at, ended_at)
                VALUES ($u, $b, $s, $t, $a, $e);
                """, ("$u", use), ("$b", startedBy), ("$s", status ?? (end is null ? "running" : "succeeded")), ("$t", test ? 1 : 0), ("$a", T(start)), ("$e", T(end)));

        public async Task<JsonObject> Call(string method, object? args = null) =>
            (await Rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct))!.AsObject();

        public Task<JsonObject> Series(object args) => Call("stats.workSeries", args);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task TeamAndTextFiltersSelectTheSameSpansForEveryMetric()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada", "Beta:Bob");
        var login = rig.Tell("Alpha", "Ada", "login");
        var notes = rig.Tell("Alpha", "Ada", "notes");
        var beta = rig.Tell("Beta", "Bob", "login");
        rig.Run("Alpha", "Ada", login, Start, Start.AddHours(2));
        rig.Run("Alpha", "Ada", notes, Start.AddHours(1), Start.AddHours(3));
        rig.Run("Beta", "Bob", beta, Start.AddHours(1), Start.AddHours(4));
        rig.Script("Alpha", "Tidy");
        rig.Run("Alpha", "Tidy", login, Start, Start.AddHours(8));
        rig.Clock.Now = Start.AddDays(1);
        await Check(new { }, 7, 4, 2, 3);
        await Check(new { teamId = rig.Teams["Alpha"] }, 4, 3, 1, 2);
        await Check(new { teamId = rig.Teams["Beta"] }, 3, 3, 1, 1);
        await Check(new { q = "notes" }, 2, 2, 1, 1);
        await Check(new { q = "login" }, 5, 4, 2, 2);
        await Check(new { teamId = rig.Teams["Alpha"], q = "login" }, 2, 2, 1, 1);
        await Check(new { q = "no matching work" }, 0, 0, 0, 0);

        async Task Check(object filter, long agentHours, long busyHours, int agents, int peak)
        {
            var series = await rig.Series(new { filter, bucket = "day", from = "2026-11-18", to = "2026-11-18", tz = "UTC" });
            var b = Assert.Single(series["buckets"]!.AsArray())!.AsObject();
            Assert.Equal(new[] { "start", "deliverables", "agentMs", "scriptMs", "busyMs", "agents", "peakAgents" }.Order(), b.Select(x => x.Key).Order());
            Assert.Equal(agentHours * 3_600_000, b["agentMs"]!.GetValue<long>());
            Assert.Equal(busyHours * 3_600_000, b["busyMs"]!.GetValue<long>());
            Assert.Equal(agents, b["agents"]!.GetValue<int>());
            Assert.Equal(peak, b["peakAgents"]!.GetValue<int>());
        }
    }
}