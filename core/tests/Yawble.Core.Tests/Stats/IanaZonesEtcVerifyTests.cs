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

public class IanaZonesEtcVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Bypasses()
    {
        var data = new TheoryData<string>();
        foreach (var id in new[] {
            "Etc/GMT+13", "Etc/GMT-15", "Etc/GMT+05", "Etc/GMT-00", "Etc/GMT+00",
            "Etc/GMT+5:30", "etc/gmt+5", "ETC/GMT+5", "Etc/gmt+5", "Etc/GMT+", "Etc/GMT-",
            "Etc/GMT++5", "Etc/GMT+-5", "Etc/GMT 5", " Etc/GMT+5", "Etc/GMT+5 ",
            "Etc/GMT+5\0", "Etc/GMT+5\r", "Etc/GMT+5\n", "Etc/GMT+5\t",
            "Etc/GMT+\u0665", "Etc/GMT+\uFF15", "Etc/GMT\uFF0B5", "Etc/GMT\u22125",
            "Etc/GMT+1e1", "Etc/GMT+0x5", "Etc/GMT+12.0", "Etc/GMT/../GMT+5",
            "Etc/GMT+5/x", "Etc/UTC+5", "GMT+5", "Etc/GMT+2147483648", "Etc/GMT+" + new string('9', 4096)
        }) data.Add(id);
        return data;
    }

    [Theory]
    [MemberData(nameof(Bypasses))]
    public async Task Bypass_IsNullThroughBothPaths_AndBadParamsThroughRpc(string tz)
    {
        Assert.Null(IanaZones.FromTable(tz));
        Assert.Null(IanaZones.Find(tz));
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var error = await Assert.ThrowsAsync<RpcException>(() => rig.Series(new {
            from = "2026-07-15", to = "2026-07-15", bucket = "day", tz
        }));
        Assert.Equal("bad_params", error.Code);
    }

    [Theory]
    [InlineData("Etc/GMT+5", "day", "2026-07-15", "2026-07-15T05:00:00Z", 24)]
    [InlineData("Etc/GMT-14", "day", "2026-07-15", "2026-07-14T10:00:00Z", 24)]
    [InlineData("Etc/GMT0", "day", "2026-07-15", "2026-07-15T00:00:00Z", 24)]
    [InlineData("Etc/GMT+12", "day", "2026-07-15", "2026-07-15T12:00:00Z", 24)]
    [InlineData("Etc/GMT-0", "day", "2026-07-15", "2026-07-15T00:00:00Z", 24)]
    [InlineData("Etc/GMT+5", "week", "2026-07-15", "2026-07-13T05:00:00Z", 168)]
    [InlineData("Etc/GMT-14", "week", "2026-07-15", "2026-07-12T10:00:00Z", 168)]
    [InlineData("Etc/GMT0", "week", "2026-07-15", "2026-07-13T00:00:00Z", 168)]
    [InlineData("Etc/GMT+5", "week", "2026-03-08", "2026-03-02T05:00:00Z", 168)]
    [InlineData("Etc/GMT+5", "week", "2026-11-01", "2026-10-26T05:00:00Z", 168)]
    [InlineData("Europe/London", "day", "2026-07-15", "2026-07-14T23:00:00Z", 24)]
    [InlineData("America/Argentina/Buenos_Aires", "day", "2026-07-15", "2026-07-15T03:00:00Z", 24)]
    [InlineData("UTC", "day", "2026-07-15", "2026-07-15T00:00:00Z", 24)]
    public async Task RpcBuckets_HaveExpectedStartsAndFixedDurations(string tz, string bucket, string date, string expected, int hours)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var result = await rig.Series(new { from = date, to = date, bucket, tz });
        var first = result["buckets"]!.AsArray()[0]!["start"]!.GetValue<string>();
        Assert.Equal(expected, first);
        Assert.Equal(tz, result["tz"]!.GetValue<string>());
        var zone = IanaZones.FromTable(tz)!;
        var at = DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture);
        var bounds = WorkSeries.Boundaries(at, at, bucket, zone);
        Assert.Equal(TimeSpan.FromHours(hours), bounds[1] - bounds[0]);
    }

    [Theory]
    [InlineData(30, "day", "week")]
    [InlineData(183, "week", "month")]
    [InlineData(731, "month", "quarter")]
    public void CoreEdges_AreInclusiveToTheMillisecond(int days, string atEdge, string after)
    {
        var end = Start.AddDays(days);
        Assert.Equal(atEdge, WorkSeries.DefaultBucket(Start, end.AddMilliseconds(-1)));
        Assert.Equal(atEdge, WorkSeries.DefaultBucket(Start, end));
        Assert.Equal(after, WorkSeries.DefaultBucket(Start, end.AddMilliseconds(1)));
        Assert.Equal(after, WorkSeries.DefaultBucket(Start, end.AddHours(12)));
        Assert.Equal(after, WorkSeries.DefaultBucket(Start, end.AddDays(1)));
    }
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

}
