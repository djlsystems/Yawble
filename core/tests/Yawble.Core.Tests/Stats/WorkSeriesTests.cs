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

/// <summary>
/// stats.workSeries: the deliverables deliverables.list shows for the same filter, counted per bucket by state, with their
/// agents' run time and the script run time, through the real UiRpc over RpcDispatcher on a temp database with a fake
/// clock (fakes only: the engine never starts, runs and script runs are rows written straight to the database). The
/// buckets' math (DST days, each bucket's period start, the default bucket) is checked on WorkSeries itself.
/// </summary>
public class WorkSeriesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero); // a Wednesday

    private static DateTimeOffset U(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static TimeZoneInfo Zone(string iana) => IanaZones.Find(iana) ?? throw new InvalidOperationException($"no zone {iana}");

    private static List<string> Starts(IReadOnlyList<DateTimeOffset> bounds) => [.. bounds.Select(WorkSeries.Wire)];

    // ------------------------------------------------------------------ the buckets

    [Theory]
    // Europe/London: spring forward on 29 March 2026 (a 23-hour day), back on 25 October (25 hours).
    [InlineData("Europe/London", "2026-03-28", "2026-03-30", "2026-03-28T00:00:00Z", "2026-03-29T00:00:00Z", "2026-03-29T23:00:00Z", "2026-03-30T23:00:00Z", 23)]
    [InlineData("Europe/London", "2026-10-24", "2026-10-26", "2026-10-23T23:00:00Z", "2026-10-24T23:00:00Z", "2026-10-26T00:00:00Z", "2026-10-27T00:00:00Z", 25)]
    // America/New_York: spring forward on 8 March 2026, back on 1 November.
    [InlineData("America/New_York", "2026-03-07", "2026-03-09", "2026-03-07T05:00:00Z", "2026-03-08T05:00:00Z", "2026-03-09T04:00:00Z", "2026-03-10T04:00:00Z", 23)]
    [InlineData("America/New_York", "2026-10-31", "2026-11-02", "2026-10-31T04:00:00Z", "2026-11-01T04:00:00Z", "2026-11-02T05:00:00Z", "2026-11-03T05:00:00Z", 25)]
    public void ADstDay_StartsAtLocalMidnight_AndIs23Or25HoursLong(string tz, string from, string to, string d1, string d2, string d3, string end, int hours)
    {
        var zone = Zone(tz);
        var bounds = WorkSeries.Boundaries(WorkSeries.ParseBound(from, "from", zone, end: false), WorkSeries.ParseBound(to, "to", zone, end: true), WorkSeries.Day, zone);
        Assert.Equal([d1, d2, d3, end], Starts(bounds));
        Assert.Equal(TimeSpan.FromHours(hours), bounds[2] - bounds[1]);

        // A run over the whole of that day is that day's hours, not 24.
        var series = WorkSeries.Sum(bounds, [], [new SeriesSpan(bounds[0], bounds[3])], [], bounds[3]);
        Assert.Equal(TimeSpan.FromHours(hours).TotalMilliseconds, series[1].AgentMs);
        Assert.Equal(TimeSpan.FromHours(24).TotalMilliseconds, series[0].AgentMs);
    }

    [Theory]
    [InlineData(WorkSeries.Day, "2026-11-18T10:00:00Z", "2026-11-18T00:00:00Z", "2026-11-19T00:00:00Z")]
    [InlineData(WorkSeries.Week, "2026-11-18T10:00:00Z", "2026-11-16T00:00:00Z", "2026-11-23T00:00:00Z")] // Monday
    [InlineData(WorkSeries.Week, "2026-11-16T00:00:00Z", "2026-11-16T00:00:00Z", "2026-11-23T00:00:00Z")] // a Monday is its own week's start
    [InlineData(WorkSeries.Week, "2026-11-22T23:59:59Z", "2026-11-16T00:00:00Z", "2026-11-23T00:00:00Z")] // Sunday ends it
    [InlineData(WorkSeries.Month, "2026-11-18T10:00:00Z", "2026-11-01T00:00:00Z", "2026-12-01T00:00:00Z")]
    [InlineData(WorkSeries.Month, "2026-12-31T23:59:59Z", "2026-12-01T00:00:00Z", "2027-01-01T00:00:00Z")]
    [InlineData(WorkSeries.Quarter, "2026-11-18T10:00:00Z", "2026-10-01T00:00:00Z", "2027-01-01T00:00:00Z")]
    [InlineData(WorkSeries.Quarter, "2026-03-31T23:00:00Z", "2026-01-01T00:00:00Z", "2026-04-01T00:00:00Z")]
    [InlineData(WorkSeries.Year, "2026-11-18T10:00:00Z", "2026-01-01T00:00:00Z", "2027-01-01T00:00:00Z")]
    public void EachBucket_StartsAtItsPeriodsStart(string bucket, string at, string start, string end)
    {
        var bounds = WorkSeries.Boundaries(U(at), U(at), bucket, TimeZoneInfo.Utc);
        Assert.Equal([start, end], Starts(bounds));
    }

    [Fact]
    public void ABucketsStart_IsLocalMidnightInTheZone_GivenInUtc()
    {
        var london = Zone("Europe/London");
        // A London week in summer starts on Monday 00:00 BST, which is Sunday 23:00 UTC.
        Assert.Equal(["2026-06-14T23:00:00Z", "2026-06-21T23:00:00Z"], Starts(WorkSeries.Boundaries(U("2026-06-17T12:00:00Z"), U("2026-06-17T12:00:00Z"), WorkSeries.Week, london)));
        // A New York quarter starting in October is 04:00 UTC (EDT), the next in January 05:00 UTC (EST).
        Assert.Equal(["2026-10-01T04:00:00Z", "2027-01-01T05:00:00Z"],
            Starts(WorkSeries.Boundaries(U("2026-11-18T12:00:00Z"), U("2026-11-18T12:00:00Z"), WorkSeries.Quarter, Zone("America/New_York"))));
        // 00:30 UTC on 1 July is still 30 June in New York.
        Assert.Equal("2026-06-30T04:00:00Z", Starts(WorkSeries.Boundaries(U("2026-07-01T00:30:00Z"), U("2026-07-01T00:30:00Z"), WorkSeries.Day, Zone("America/New_York")))[0]);
    }

    [Theory]
    [InlineData(1, WorkSeries.Day)]
    [InlineData(30, WorkSeries.Day)]
    [InlineData(31, WorkSeries.Week)]
    [InlineData(183, WorkSeries.Week)]
    [InlineData(184, WorkSeries.Month)]
    [InlineData(731, WorkSeries.Month)]
    [InlineData(732, WorkSeries.Quarter)]
    public void NoBucket_IsTheDefaultForTheRange(int days, string expected) =>
        Assert.Equal(expected, WorkSeries.BucketOf(null, Start, Start.AddDays(days)));

    [Fact]
    public void ARunCrossingABoundary_IsSplit_ARunningOneCountsUpToNow_AndEmptyBucketsAreZero()
    {
        var bounds = WorkSeries.Boundaries(U("2026-11-17T00:00:00Z"), U("2026-11-21T00:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc);
        Assert.Equal(5, bounds.Count); // 17, 18, 19, 20 and the end
        var now = U("2026-11-19T10:00:00Z");
        var series = WorkSeries.Sum(bounds,
            [new SeriesDeliverable(1, U("2026-11-18T09:00:00Z"), null, null)],
            [new SeriesSpan(U("2026-11-17T23:30:00Z"), U("2026-11-18T00:30:00Z")), new SeriesSpan(U("2026-11-19T09:00:00Z"), null)],
            [new SeriesSpan(U("2026-11-18T23:00:00Z"), null)],
            now);
        Assert.Equal([30 * 60_000L, 30 * 60_000L, 60 * 60_000L, 0L], series.Select(b => b.AgentMs));
        Assert.Equal([0L, 60 * 60_000L, 10 * 3_600_000L, 0L], series.Select(b => b.ScriptMs));
        // The open deliverable is in the buckets it was open in, up to now; not before it began, not in the future.
        Assert.Equal([0, 1, 1, 0], series.Select(b => b.Open));
        Assert.All(series, b => Assert.Equal((0, 0), (b.Completed, b.Closed)));
    }

    [Fact]
    public void ADeliverable_IsOpenUntilTheBucketItEndsIn_ThenCountedByItsEndState()
    {
        var bounds = WorkSeries.Boundaries(U("2026-11-16T00:00:00Z"), U("2026-11-19T00:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc);
        var series = WorkSeries.Sum(bounds,
        [
            new SeriesDeliverable(1, U("2026-11-16T10:00:00Z"), U("2026-11-18T10:00:00Z"), "completed"),
            new SeriesDeliverable(2, U("2026-11-17T10:00:00Z"), U("2026-11-17T11:00:00Z"), "closed"),
            new SeriesDeliverable(3, U("2026-11-17T10:00:00Z"), U("2026-11-16T10:00:00Z"), "closed"), // an end before its start: ends where it began
        ], [], [], U("2026-11-20T00:00:00Z"));
        Assert.Equal([(1, 0, 0), (1, 0, 2), (0, 1, 0)], series.Select(b => (b.Open, b.Completed, b.Closed)));
    }

    [Fact]
    public void TooManyBuckets_AndFromAfterTo_AreRefused()
    {
        Assert.Throws<WorkSeriesRefusal>(() => WorkSeries.Boundaries(U("2020-01-01T00:00:00Z"), U("2026-01-01T00:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc));
        Assert.Throws<WorkSeriesRefusal>(() => WorkSeries.Boundaries(U("2026-01-02T00:00:00Z"), U("2026-01-01T00:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc));
        Assert.Equal(WorkSeries.MaxBuckets + 1, WorkSeries.Boundaries(U("2026-01-01T00:00:00Z"), U("2026-01-01T00:00:00Z").AddDays(WorkSeries.MaxBuckets), WorkSeries.Day, TimeZoneInfo.Utc).Count);
    }

    [Theory]
    [InlineData("Europe/London", true)]
    [InlineData("America/New_York", true)]
    [InlineData("Asia/Kolkata", true)]
    [InlineData("Asia/Calcutta", true)]
    [InlineData("UTC", true)]
    [InlineData("Etc/UTC", true)]
    [InlineData("Mars/Olympus_Mons", false)]
    [InlineData("GMT Standard Time", false)]   // a Windows id, not an IANA one
    [InlineData("Eastern Standard Time", false)]
    [InlineData("", false)]
    [InlineData(" Europe/London", false)]
    [InlineData("europe/london", false)]
    [InlineData("../../etc/passwd", false)]
    public void AnIanaZone_IsFoundOnEverySystem_AndNothingElseIs(string id, bool found) =>
        Assert.Equal(found, IanaZones.Find(id) is not null);

    /// <summary>
    /// The shipped core on Windows runs without ICU and finds an IANA id through its table (this test process has ICU, so
    /// the table is checked directly): every Windows id in it is a zone of this computer, and the table's zones give the
    /// same day starts over the DST changes as the IANA zones.
    /// </summary>
    [Fact]
    public void OnWindows_TheTablesZones_AreThisComputersAndGiveTheSameStarts()
    {
        Assert.Equal("GMT Standard Time", IanaZones.WindowsIdOf("Europe/London"));
        Assert.Equal("Eastern Standard Time", IanaZones.WindowsIdOf("America/New_York"));
        Assert.Null(IanaZones.WindowsIdOf("europe/london"));
        if (!OperatingSystem.IsWindows()) return;
        foreach (var id in new[] { "Europe/London", "America/New_York", "Asia/Kolkata", "Australia/Sydney", "UTC" })
        {
            var table = IanaZones.FromTable(id);
            Assert.NotNull(table);
            var system = TimeZoneInfo.FindSystemTimeZoneById(id);
            Assert.Equal(Starts(WorkSeries.Boundaries(U("2026-01-01T12:00:00Z"), U("2026-12-31T12:00:00Z"), WorkSeries.Week, system)),
                Starts(WorkSeries.Boundaries(U("2026-01-01T12:00:00Z"), U("2026-12-31T12:00:00Z"), WorkSeries.Week, table)));
            Assert.Equal(Starts(WorkSeries.Boundaries(U("2026-03-01T12:00:00Z"), U("2026-04-15T12:00:00Z"), WorkSeries.Day, system)),
                Starts(WorkSeries.Boundaries(U("2026-03-01T12:00:00Z"), U("2026-04-15T12:00:00Z"), WorkSeries.Day, table)));
        }
        using var stream = typeof(IanaZones).Assembly.GetManifestResourceStream(IanaZones.ResourceName)!;
        using var reader = new StreamReader(stream);
        var missing = new List<string>();
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && line[0] != '#' && IanaZones.FromTable(line.Split('\t')[0]) is null) missing.Add(line);
        Assert.Empty(missing);
    }

    // ------------------------------------------------------------------ the method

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

        public void HostRun(string team, string state, DateTimeOffset start, DateTimeOffset? end, long? deliverable = null) =>
            Sql("""
                INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, ended_at, state, deliverable)
                VALUES ($t, 'build', 'repo', $a, $e, $s, $d);
                """, ("$t", Teams[team]), ("$a", T(start)), ("$e", T(end)), ("$s", state), ("$d", deliverable));

        public async Task<JsonObject> Call(string method, object? args = null) =>
            (await Rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct))!.AsObject();

        public Task<JsonObject> Series(object args) => Call("stats.workSeries", args);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static List<string> StartsOf(JsonObject series) => [.. series["buckets"]!.AsArray().Select(b => b!["start"]!.GetValue<string>())];

    private static List<(int Open, int Completed, int Closed)> States(JsonObject series) =>
        [.. series["buckets"]!.AsArray().Select(b => (b!["deliverables"]!["open"]!.GetValue<int>(), b["deliverables"]!["completed"]!.GetValue<int>(), b["deliverables"]!["closed"]!.GetValue<int>()))];

    private static List<long> Ms(JsonObject series, string key) => [.. series["buckets"]!.AsArray().Select(b => b![key]!.GetValue<long>())];

    private static List<int> Counts(JsonObject series, string key) => [.. series["buckets"]!.AsArray().Select(b => b![key]!.GetValue<int>())];

    private static long Min(double minutes) => (long)(minutes * 60_000);

    /// <summary>Two teams: Alpha (Ada, and the script Tidy) and Beta (Bob), deliverables over two days, runs and script runs.</summary>
    private static async Task<(Rig Rig, long Open, long Done, long Closed, long Expired)> SeededAsync()
    {
        var rig = await Rig.CreateAsync("Alpha:Ada", "Beta:Bob");
        var open = rig.Tell("Alpha", "Ada", "Fix the login bug");   // 18 Nov 09:01, still open
        var done = rig.Tell("Alpha", "Ada", "Write the notes");     // 09:02
        rig.Complete(done, "Alpha/Ada");                            // 09:03
        rig.Clock.Now = U("2026-11-19T09:00:00Z");
        var closed = rig.Tell("Beta", "Bob", "Try the old parser"); // 19 Nov 09:01
        rig.Close(closed);
        var expired = rig.Tell("Beta", "Bob", "Look at the flaky test");
        rig.Expire(expired);

        // Ada's runs of the open one: across midnight, and one still running. An interactive session (no bus run) is not a deliverable's.
        rig.Run("Alpha", "Ada", open, U("2026-11-18T23:30:00Z"), U("2026-11-19T00:30:00Z"));
        rig.Run("Alpha", "Ada", open, U("2026-11-19T09:00:00Z"), null);
        rig.Record("Alpha", "Ada", null, U("2026-11-18T10:00:00Z"), U("2026-11-18T11:00:00Z"));
        // Bob's run of the closed one.
        rig.Run("Beta", "Bob", closed, U("2026-11-19T09:01:00Z"), U("2026-11-19T09:21:00Z"));

        // The script: a trigger's run (the team's), a Test run and a skipped one (left out), and a run a tell to it
        // started in the open deliverable (the deliverable's), still running. Its member's bus run is not agent time.
        var tidy = rig.Script("Alpha", "Tidy");
        rig.ScriptRun(tidy, "trigger:1", U("2026-11-18T12:00:00Z"), U("2026-11-18T12:10:00Z"));
        rig.ScriptRun(tidy, "test:concierge", U("2026-11-18T13:00:00Z"), U("2026-11-18T14:00:00Z"), test: true);
        rig.ScriptRun(tidy, "trigger:1", U("2026-11-18T12:05:00Z"), U("2026-11-18T12:05:00Z"), status: "skipped");
        rig.Run("Alpha", "Tidy", open, U("2026-11-19T09:30:00Z"), null);
        rig.ScriptRun(tidy, "tell", U("2026-11-19T09:30:00Z"), null);
        rig.Clock.Now = U("2026-11-19T10:00:00Z");
        return (rig, open, done, closed, expired);
    }

    [Fact]
    public async Task TheSeries_CountsDeliverablesByState_AgentTime_AndScriptTime_PerDay()
    {
        var (rig, _, _, _, _) = await SeededAsync();
        await using var _r = rig;
        var series = await rig.Series(new { filter = new { }, bucket = "day", from = "2026-11-17", to = "2026-11-20", tz = "UTC" });

        Assert.Equal(["2026-11-17T00:00:00Z", "2026-11-18T00:00:00Z", "2026-11-19T00:00:00Z", "2026-11-20T00:00:00Z"], StartsOf(series));
        Assert.Equal(("day", "UTC", "2026-11-21T00:00:00Z"), (series["bucket"]!.GetValue<string>(), series["tz"]!.GetValue<string>(), series["end"]!.GetValue<string>()));
        Assert.Equal([(0, 0, 0), (1, 1, 0), (1, 0, 2), (0, 0, 0)], States(series));
        Assert.Equal([0, Min(30), Min(30 + 60 + 20), 0], Ms(series, "agentMs"));
        Assert.Equal([0, Min(10), Min(30), 0], Ms(series, "scriptMs"));
        // Busy is the union of the same runs: Bob's 20 minutes fall inside Ada's running hour. The script's member is no agent.
        Assert.Equal([0, Min(30), Min(30 + 60), 0], Ms(series, "busyMs"));
        Assert.Equal([0, 1, 2, 0], Counts(series, "agents"));
        Assert.Equal([0, 1, 2, 0], Counts(series, "peakAgents"));
        Assert.All(series["buckets"]!.AsArray(), b => Assert.Equal(
            ["start", "deliverables", "agentMs", "scriptMs", "hostMs", "busyMs", "agents", "peakAgents"], b!.AsObject().Select(kv => kv.Key)));
    }

    [Fact]
    public async Task OneMemberInTwoDeliverablesAtOnce_IsOneAgent_TwoAtPeak_AndTheFilterKeepsOnlyItsRuns()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada:Cy");
        var a = rig.Tell("Alpha", "Ada", "Fix the login bug");
        var b = rig.Tell("Alpha", "Ada", "Write the notes");
        rig.Run("Alpha", "Ada", a, U("2026-11-18T10:00:00Z"), U("2026-11-18T11:00:00Z"));
        rig.Run("Alpha", "Ada", b, U("2026-11-18T10:30:00Z"), U("2026-11-18T11:30:00Z"));
        rig.Run("Alpha", "Cy", b, U("2026-11-18T11:30:00Z"), U("2026-11-18T12:00:00Z")); // back to back with Ada's
        rig.Clock.Now = U("2026-11-19T00:00:00Z");

        var all = await rig.Series(new { bucket = "day", from = "2026-11-18", to = "2026-11-18", tz = "UTC" });
        Assert.Equal([Min(60 + 60 + 30)], Ms(all, "agentMs"));
        Assert.Equal([Min(120)], Ms(all, "busyMs"));
        Assert.Equal([2], Counts(all, "agents"));
        Assert.Equal([2], Counts(all, "peakAgents"));

        var login = await rig.Series(new { filter = new { q = "login" }, bucket = "day", from = "2026-11-18", to = "2026-11-18", tz = "UTC" });
        Assert.Equal([Min(60)], Ms(login, "busyMs"));
        Assert.Equal([1], Counts(login, "agents"));
        Assert.Equal([1], Counts(login, "peakAgents"));
    }

    [Fact]
    public async Task TheFilter_ChoosesTheDeliverables_TheirRuns_AndTheScriptTimeOfItsTeams()
    {
        var (rig, _, _, _, _) = await SeededAsync();
        await using var _r = rig;
        var range = new { from = "2026-11-18", to = "2026-11-19", tz = "UTC", bucket = "day" };

        var beta = await rig.Series(new { filter = new { teamId = rig.Teams["Beta"] }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([(0, 0, 0), (0, 0, 2)], States(beta));
        Assert.Equal([0, Min(20)], Ms(beta, "agentMs"));
        Assert.Equal([0L, 0L], Ms(beta, "scriptMs")); // Alpha's script is not Beta's

        // A text filter keeps the notes only: none of the open one's runs, nor the script run it holds.
        var notes = await rig.Series(new { filter = new { q = "notes" }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([(0, 1, 0), (0, 0, 0)], States(notes));
        Assert.Equal([0L, 0L], Ms(notes, "agentMs"));
        Assert.Equal([Min(10), 0], Ms(notes, "scriptMs")); // the trigger's run is the team's (every team in this filter)

        var open = await rig.Series(new { filter = new { state = "open", teamId = rig.Teams["Alpha"] }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([(1, 0, 0), (1, 0, 0)], States(open));
        Assert.Equal([Min(10), Min(30)], Ms(open, "scriptMs"));
    }

    [Fact]
    public async Task HostMs_CountsRunningTimeOnly_AttributedByDeliverableOrTeam_AndNeverChangesAgentTime()
    {
        var (rig, open, done, _, _) = await SeededAsync();
        await using var _r = rig;
        var range = new { from = "2026-11-18", to = "2026-11-19", tz = "UTC", bucket = "day" };
        var before = await rig.Series(new { filter = new { }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([0L, 0L], Ms(before, "hostMs")); // no host runs: every bucket carries 0

        rig.HostRun("Alpha", "done", U("2026-11-18T14:00:00Z"), U("2026-11-18T14:10:00Z"), deliverable: done);   // tied to the notes
        rig.HostRun("Alpha", "done", U("2026-11-18T15:00:00Z"), U("2026-11-18T15:05:00Z"));                      // tied to none: Alpha's
        rig.HostRun("Alpha", "done", U("2026-11-18T16:00:00Z"), U("2026-11-18T16:20:00Z"), deliverable: open);   // parallel with the next
        rig.HostRun("Alpha", "stopped", U("2026-11-18T16:10:00Z"), U("2026-11-18T16:30:00Z"), deliverable: open);
        rig.HostRun("Alpha", "done", U("2026-11-18T23:50:00Z"), U("2026-11-19T00:10:00Z"));                      // across midnight
        rig.HostRun("Alpha", "refused", U("2026-11-18T17:00:00Z"), U("2026-11-18T17:30:00Z"));
        rig.HostRun("Alpha", "not-run", U("2026-11-18T17:00:00Z"), U("2026-11-18T17:30:00Z"));
        rig.HostRun("Alpha", "queued", U("2026-11-18T17:00:00Z"), null);
        rig.HostRun("Alpha", "running", U("2026-11-19T09:40:00Z"), null);                                        // up to now (10:00)
        rig.HostRun("Alpha", "interrupted", U("2026-11-19T08:00:00Z"), U("2026-11-19T08:15:00Z"));               // the app's exit is its ended_at
        rig.HostRun("Alpha", "interrupted", U("2026-11-19T07:00:00Z"), null);                                    // no known end: nothing, never up to now

        var all = await rig.Series(new { filter = new { }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([Min(10 + 5 + 20 + 20 + 10), Min(10 + 20 + 15)], Ms(all, "hostMs"));
        Assert.Equal(Ms(before, "agentMs"), Ms(all, "agentMs"));
        Assert.Equal(Ms(before, "busyMs"), Ms(all, "busyMs"));
        Assert.Equal(Counts(before, "agents"), Counts(all, "agents"));
        Assert.Equal(Counts(before, "peakAgents"), Counts(all, "peakAgents"));

        // The notes only: its own run, and the team-tied ones while the filter keeps the team; not the open deliverable's.
        var notes = await rig.Series(new { filter = new { q = "notes" }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([Min(10 + 5 + 10), Min(10 + 20 + 15)], Ms(notes, "hostMs"));

        // Beta's filter keeps none of Alpha's runs.
        var beta = await rig.Series(new { filter = new { teamId = rig.Teams["Beta"] }, range.from, range.to, range.tz, range.bucket });
        Assert.Equal([0L, 0L], Ms(beta, "hostMs"));
    }

    [Fact]
    public void HostRuns_SplitAtBucketBoundaries_AddUpInParallel_AndLeaveAgentAndBusyTimeAlone()
    {
        var bounds = WorkSeries.Boundaries(U("2026-11-18T00:00:00Z"), U("2026-11-19T12:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc);
        var now = U("2026-11-19T12:00:00Z");
        var host = new[]
        {
            new SeriesSpan(U("2026-11-18T23:00:00Z"), U("2026-11-19T01:00:00Z")),
            new SeriesSpan(U("2026-11-18T23:30:00Z"), U("2026-11-19T00:30:00Z")),
            new SeriesSpan(U("2026-11-19T11:00:00Z"), null),
        };
        var agents = new[] { new SeriesSpan(U("2026-11-18T10:00:00Z"), U("2026-11-18T11:00:00Z"), 1) };
        var with = WorkSeries.Sum(bounds, [], agents, [], now, host);
        var without = WorkSeries.Sum(bounds, [], agents, [], now);
        Assert.Equal([Min(60 + 30), Min(60 + 30 + 60)], with.Select(b => b.HostMs));
        Assert.Equal([0L, 0L], without.Select(b => b.HostMs));
        Assert.Equal(without.Select(b => (b.AgentMs, b.BusyMs, b.Agents, b.PeakAgents, b.ScriptMs)), with.Select(b => (b.AgentMs, b.BusyMs, b.Agents, b.PeakAgents, b.ScriptMs)));
    }

    /// <summary>The filters deliverables.list takes, each as its own case: the series counts exactly the rows the list shows.</summary>
    public static TheoryData<string> Filters() =>
    [
        "{}", """{"teamId":"Alpha"}""", """{"teamId":"Beta"}""", """{"q":"login"}""", """{"q":"Bob"}""", """{"q":"nothing matches this"}""",
        """{"state":"all"}""", """{"state":"open"}""", """{"state":"done"}""", """{"state":"closed"}""", """{"state":"needs-you"}""",
        """{"state":"expired"}""", """{"state":"idle"}""", """{"goal":"G"}""", """{"goal":"none"}""", """{"retros":true}""",
        """{"retros":false}""", """{"teamId":"Alpha","q":"fix","state":"open"}""",
    ];

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task EachFilter_CountsExactlyWhatDeliverablesListShows(string filterJson)
    {
        var (rig, open, done, _, _) = await SeededAsync();
        await using var _r = rig;
        rig.Tell("Alpha", "Ada", "Retro of the notes", retroOf: done);
        var asking = rig.Tell("Beta", "Bob", "Pick a colour");
        rig.Say(asking, MessageTypes.NeedsDecision, "Beta/Bob", new { question = "dark or light?" });
        var goal = (await rig.Call("goals.save", new { name = "Launch" }))["id"]!.GetValue<long>();
        await rig.Call("goals.assign", new { deliverable = open, goal });
        await rig.Call("goals.assign", new { deliverable = asking, goal });

        var filter = JsonNode.Parse(filterJson)!.AsObject();
        if (filter["teamId"] is JsonValue team) filter["teamId"] = rig.Teams[team.GetValue<string>()];
        if (filter["goal"] is JsonValue g && g.GetValue<string>() == "G") filter["goal"] = goal;

        var listArgs = (JsonObject)filter.DeepClone();
        listArgs["limit"] = 1000;
        var list = (await rig.Rpc.DispatchAsync("deliverables.list", listArgs, Ct))!.AsObject();
        var shown = list["deliverables"]!.AsArray().Count;

        // One year bucket holds every deliverable's whole life: each is counted once.
        var series = (await rig.Rpc.DispatchAsync("stats.workSeries", new JsonObject
        {
            ["filter"] = filter.DeepClone(), ["bucket"] = "year", ["from"] = "2026-11-01", ["to"] = "2026-11-30", ["tz"] = "UTC",
        }, Ct))!.AsObject();
        var counted = States(series).Sum(s => s.Open + s.Completed + s.Closed);
        Assert.Equal(shown, counted);
        Assert.Single(series["buckets"]!.AsArray());
    }

    [Fact]
    public async Task TheListsRowCap_IsNotApplied()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        for (var i = 0; i < 4; i++) rig.Complete(rig.Tell("Alpha", "Ada", "job " + i), "Alpha/Ada");
        var list = await rig.Call("deliverables.list", new { limit = 1 });
        Assert.True(list["truncated"]!.GetValue<bool>());
        var series = await rig.Series(new { filter = new { limit = 1 }, bucket = "year", from = "2026-11-18", to = "2026-11-18", tz = "UTC" });
        Assert.Equal([(0, 4, 0)], States(series));
    }

    [Fact]
    public async Task NoBucket_UsesTheRangesDefault_AndNoTz_ThisComputersZone()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var month = await rig.Series(new { from = "2026-01-01", to = "2026-12-31", tz = "Europe/London" });
        Assert.Equal("month", month["bucket"]!.GetValue<string>());
        Assert.Equal(12, month["buckets"]!.AsArray().Count);
        Assert.Equal("2026-06-01T00:00:00Z".Length, StartsOf(month)[5].Length);
        Assert.Equal("2026-05-31T23:00:00Z", StartsOf(month)[5]); // June starts at midnight BST
        Assert.All(States(month), s => Assert.Equal((0, 0, 0), s)); // empty periods are there, as zeros

        var local = await rig.Series(new { from = "2026-11-18", to = "2026-11-18" });
        Assert.Equal(TimeZoneInfo.Local.Id, local["tz"]!.GetValue<string>());
        Assert.Equal(WorkSeries.Wire(WorkSeries.LocalMidnight(new DateOnly(2026, 11, 18), TimeZoneInfo.Local)), StartsOf(local)[0]);
    }

    /// <summary>
    /// The fixed-offset zones Etc/GMT+N and Etc/GMT-N (sign inverted, POSIX) are taken on every system: Etc/GMT+5 is
    /// UTC-05:00, so its days start at 05:00Z; Etc/GMT-14 is UTC+14:00, so they start at 10:00Z the day before.
    /// </summary>
    [Theory]
    [InlineData("Etc/GMT+5", "2026-11-17T05:00:00Z", "2026-11-18T05:00:00Z", "2026-11-19T05:00:00Z")]
    [InlineData("Etc/GMT-14", "2026-11-16T10:00:00Z", "2026-11-17T10:00:00Z", "2026-11-18T10:00:00Z")]
    [InlineData("Etc/GMT0", "2026-11-17T00:00:00Z", "2026-11-18T00:00:00Z", "2026-11-19T00:00:00Z")]
    public async Task AnEtcGmtZone_GivesDaysAtItsFixedOffset(string tz, string d1, string d2, string end)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var series = await rig.Series(new { bucket = "day", from = "2026-11-17", to = "2026-11-18", tz });
        Assert.Equal(tz, series["tz"]!.GetValue<string>());
        Assert.Equal([d1, d2], StartsOf(series));
        Assert.Equal(end, series["end"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Etc/GMT+13")]
    [InlineData("Etc/GMT-15")]
    [InlineData("Etc/GMT+05")]
    [InlineData("Etc/GMT+5:30")]
    [InlineData("etc/gmt+5")]
    [InlineData("Etc/GMT++5")]
    [InlineData("Etc/GMT+")]
    [InlineData("Etc/GMT+5 ")]
    public async Task AnEtcGmtZoneOutsideTheIanaOnes_IsBadParams(string tz)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Series(new { bucket = "day", from = "2026-11-17", to = "2026-11-18", tz }));
        Assert.Equal("bad_params", e.Code);
    }

    [Fact]
    public async Task TwoComputersAskedWithOneZone_GiveTheSameStarts_WhateverTheirOwnZone()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var a = await rig.Series(new { from = "2026-11-02T00:00:00-05:00", to = "2026-11-09T00:00:00-05:00", bucket = "week", tz = "America/New_York" });
        var b = await rig.Series(new { from = "2026-11-02T05:00:00Z", to = "2026-11-09T05:00:00Z", bucket = "week", tz = "America/New_York" });
        Assert.Equal(StartsOf(a), StartsOf(b));
        Assert.Equal(["2026-11-02T05:00:00Z"], StartsOf(a)); // to is the end of the range: the week it starts is not in it
        Assert.Equal("2026-11-09T05:00:00Z", a["end"]!.GetValue<string>());
    }

    /// <summary>Bad inputs, each a bad-request error (never a crash), naming what is wrong.</summary>
    public static TheoryData<string, string> BadCalls() => new()
    {
        { """{"from":"2026-11-01","to":"2026-11-30","bucket":"hour"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","bucket":"Week"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","bucket":7}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","bucket":""}""", "bad_params" },
        { """{"to":"2026-11-30"}""", "bad_params" },
        { """{"from":"2026-11-01"}""", "bad_params" },
        { """{"from":"2026-13-01","to":"2026-11-30"}""", "bad_params" },
        { """{"from":"2026-02-30","to":"2026-11-30"}""", "bad_params" },
        { """{"from":"yesterday","to":"2026-11-30"}""", "bad_params" },
        { """{"from":"2026-11-01T10:00","to":"2026-11-30"}""", "bad_params" },
        { """{"from":"2026-11-01T10:00:00","to":"2026-11-30"}""", "bad_params" },
        { """{"from":1700000000,"to":"2026-11-30"}""", "bad_params" },
        { """{"from":"0001-01-01","to":"2026-11-30","bucket":"year"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"9999-12-31","bucket":"year"}""", "bad_params" },
        { """{"from":"2026-12-01","to":"2026-11-30"}""", "bad_params" },
        { """{"from":"2000-01-01","to":"2026-11-30","bucket":"day"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","tz":"Mars/Olympus_Mons"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","tz":"Pacific Standard Time"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","tz":""}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","tz":5}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":"all"}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":[]}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":{"state":"bogus"}}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":{"teamId":"x"}}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":{"limit":"x"}}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":{"goal":"x"}}""", "bad_params" },
        { """{"from":"2026-11-01","to":"2026-11-30","filter":{"teamId":999}}""", "no_such_team" },
    };

    [Theory]
    [MemberData(nameof(BadCalls))]
    public async Task ABadInput_IsABadRequest(string json, string code)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        rig.Tell("Alpha", "Ada", "something");
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("stats.workSeries", JsonNode.Parse(json)!.AsObject(), Ct));
        Assert.Equal(code, e.Code);
    }
}
