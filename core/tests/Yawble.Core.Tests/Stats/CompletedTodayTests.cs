using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// deliverables.list's counts.completedToday counts the local day of its tz the way stats.workSeries' Day bucket does: a
/// completed deliverable whose end (its span's end, else its end message) falls in [local midnight today, the next local
/// midnight) there. Through the real UiRpc over RpcDispatcher on a temp database with a fake clock (fakes only: the engine
/// never starts; each deliverable's messages are written straight to the log at the times the test sets).
/// </summary>
public class CompletedTodayTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset U(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private const string NewYork = "America/New_York"; // EST in November: UTC-5

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(U("2026-11-17T12:00:00Z"));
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

        /// <summary>A deliverable told an hour before <paramref name="end"/> and ended at <paramref name="end"/> by <paramref name="type"/>.</summary>
        public long EndedAt(string team, string member, DateTimeOffset end, string type = MessageTypes.DeliverableCompleted)
        {
            Clock.Now = end.AddHours(-1);
            var w = Store.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/" + member, new JsonObject { ["text"] = "job" }.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
            Clock.Now = end;
            object payload = type == MessageTypes.DeliverableClosed ? new { reason = "not needed" } : new { delivered = "done" };
            Store.Append(new NewMessage(type, JsonSerializer.Serialize(payload), $"{team}/{member}", Store.Deliverable(w)[^1].Seq));
            return w;
        }

        public long Open(string team, string member, DateTimeOffset at)
        {
            Clock.Now = at;
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/" + member, new JsonObject { ["text"] = "open job" }.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        public async Task<JsonObject> Call(string method, JsonObject args) => (await Rpc.DispatchAsync(method, args, Ct))!.AsObject();

        public async Task<JsonObject> Counts(JsonObject? args = null) => (await Call("deliverables.list", args ?? new JsonObject()))["counts"]!.AsObject();

        public async Task<int> CompletedToday(string? tz, JsonObject? filter = null)
        {
            var args = filter?.DeepClone().AsObject() ?? new JsonObject();
            if (tz is not null) args["tz"] = tz;
            return (await Counts(args))["completedToday"]!.GetValue<int>();
        }

        /// <summary>stats.workSeries' Day bucket for today (its last bucket, to = now): how many it counts as completed.</summary>
        public async Task<int> ChartToday(string tz, JsonObject? filter = null)
        {
            var args = new JsonObject
            {
                ["bucket"] = "day", ["from"] = Clock.Now.AddDays(-6).ToString("O", CultureInfo.InvariantCulture),
                ["to"] = Clock.Now.ToString("O", CultureInfo.InvariantCulture), ["tz"] = tz,
            };
            if (filter is not null) args["filter"] = filter.DeepClone();
            var buckets = (await Call("stats.workSeries", args))["buckets"]!.AsArray();
            return buckets[^1]!["deliverables"]!["completed"]!.GetValue<int>();
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task CompletedToday_CountsTheLocalDayOfTz_NotTheUtcDay()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var lastEvening = rig.EndedAt("Alpha", "Ada", U("2026-11-18T04:30:00Z")); // 23:30 on the 17th in New York; the 18th in UTC
        var evening = rig.EndedAt("Alpha", "Ada", U("2026-11-18T23:30:00Z"));     // 18:30 on the 18th in New York
        var lateNight = rig.EndedAt("Alpha", "Ada", U("2026-11-19T04:30:00Z"));   // 23:30 on the 18th in New York; the 19th in UTC
        rig.EndedAt("Alpha", "Ada", U("2026-11-19T04:35:00Z"), MessageTypes.DeliverableClosed); // closed today: never "completed"
        rig.Open("Alpha", "Ada", U("2026-11-19T04:40:00Z"));
        rig.Clock.Now = U("2026-11-19T04:50:00Z"); // 23:50 on the 18th in New York
        Assert.True(lastEvening < evening && evening < lateNight);

        // New York: the 18th there holds 23:30 UTC (not the next day) and 04:30 UTC the next day; 04:30 UTC on the 18th was the 17th.
        Assert.Equal(2, await rig.CompletedToday(NewYork));
        // UTC: the 19th holds only the 04:30 one.
        Assert.Equal(1, await rig.CompletedToday("UTC"));

        // An hour on, it is the 19th in New York too: the day starts empty there.
        rig.Clock.Now = U("2026-11-19T05:30:00Z");
        Assert.Equal(0, await rig.CompletedToday(NewYork));
        rig.EndedAt("Alpha", "Ada", U("2026-11-19T05:40:00Z")); // 00:40 on the 19th in New York
        rig.Clock.Now = U("2026-11-19T05:50:00Z");
        Assert.Equal(1, await rig.CompletedToday(NewYork));
        Assert.Equal(2, await rig.CompletedToday("UTC"));
    }

    [Fact]
    public async Task OnlyCompletedToday_DependsOnTz_EveryOtherCountIsTheSame()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        rig.EndedAt("Alpha", "Ada", U("2026-11-18T23:30:00Z"));
        rig.EndedAt("Alpha", "Ada", U("2026-11-19T04:30:00Z"));
        rig.EndedAt("Alpha", "Ada", U("2026-11-19T04:31:00Z"), MessageTypes.DeliverableClosed);
        rig.Open("Alpha", "Ada", U("2026-11-19T04:40:00Z"));
        rig.Clock.Now = U("2026-11-19T04:50:00Z");

        var ny = await rig.Counts(new JsonObject { ["tz"] = NewYork });
        var utc = await rig.Counts(new JsonObject { ["tz"] = "UTC" });
        Assert.Equal((2, 1), (ny["completedToday"]!.GetValue<int>(), utc["completedToday"]!.GetValue<int>()));
        ny.Remove("completedToday");
        utc.Remove("completedToday");
        Assert.True(JsonNode.DeepEquals(ny, utc), $"{ny.ToJsonString()} vs {utc.ToJsonString()}");
        Assert.Equal((4, 1, 2, 1), (ny["all"]!.GetValue<int>(), ny["open"]!.GetValue<int>(), ny["done"]!.GetValue<int>(), ny["closed"]!.GetValue<int>()));
    }

    [Fact]
    public async Task WithoutTz_TheComputersOwnZoneCounts()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var ends = new[] { U("2026-11-18T04:30:00Z"), U("2026-11-18T12:00:00Z"), U("2026-11-18T23:30:00Z"), U("2026-11-19T04:30:00Z") };
        foreach (var end in ends) rig.EndedAt("Alpha", "Ada", end);
        rig.Clock.Now = U("2026-11-19T04:50:00Z");
        var (start, next) = WorkSeries.DayOf(rig.Clock.Now, TimeZoneInfo.Local);
        Assert.Equal(ends.Count(e => e >= start && e < next), await rig.CompletedToday(tz: null));
    }

    [Theory]
    [InlineData(NewYork)]
    [InlineData("UTC")]
    [InlineData("Asia/Kolkata")]
    [InlineData("Pacific/Auckland")]
    public async Task CompletedToday_IsTheChartsTodayCompleted_ForTheSameFilterAndZone(string tz)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada", "Beta:Bob");
        foreach (var (team, member, end) in new[]
        {
            ("Alpha", "Ada", "2026-11-18T04:30:00Z"), ("Alpha", "Ada", "2026-11-18T11:00:00Z"), ("Beta", "Bob", "2026-11-18T13:00:00Z"),
            ("Alpha", "Ada", "2026-11-18T23:30:00Z"), ("Beta", "Bob", "2026-11-19T01:00:00Z"), ("Alpha", "Ada", "2026-11-19T04:30:00Z"),
        })
            rig.EndedAt(team, member, U(end));
        rig.EndedAt("Beta", "Bob", U("2026-11-19T04:31:00Z"), MessageTypes.DeliverableClosed);
        rig.Open("Alpha", "Ada", U("2026-11-19T04:40:00Z"));
        rig.Clock.Now = U("2026-11-19T04:50:00Z");

        foreach (var filter in new JsonObject?[] { null, new() { ["teamId"] = rig.Teams["Alpha"] }, new() { ["teamId"] = rig.Teams["Beta"], ["state"] = "done" }, new() { ["q"] = "job" } })
        {
            var today = await rig.CompletedToday(tz, filter);
            Assert.Equal(await rig.ChartToday(tz, filter), today);
        }
        Assert.True(await rig.CompletedToday(tz) > 0); // the comparison is not of two zeros
    }

    [Theory]
    [InlineData("""{"tz":"Mars/Olympus_Mons"}""")]
    [InlineData("""{"tz":"Pacific Standard Time"}""")]
    [InlineData("""{"tz":""}""")]
    [InlineData("""{"tz":5}""")]
    [InlineData("""{"tz":{"id":"UTC"}}""")]
    public async Task ABadTz_IsBadParams_InStatsWorkSeriesWords(string json)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        rig.Open("Alpha", "Ada", U("2026-11-18T10:00:00Z"));
        var list = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("deliverables.list", JsonNode.Parse(json)!.AsObject(), Ct));
        Assert.Equal("bad_params", list.Code);
        var series = JsonNode.Parse(json)!.AsObject();
        series["from"] = "2026-11-01";
        series["to"] = "2026-11-30";
        var chart = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("stats.workSeries", series, Ct));
        Assert.Equal((chart.Code, chart.Message), (list.Code, list.Message));
    }

    // ------------------------------------------------------------------ the day and the end, on WorkSeries itself

    private static DeliverableHead Head(DateTimeOffset first, DateTimeOffset? endAt, DateTimeOffset? spanEnd, bool ended = true) =>
        new(1, first, endAt ?? first, 2, 2, ended, null, null, ended ? MessageTypes.DeliverableCompleted : null, endAt, spanEnd);

    [Fact]
    public void TheEnd_IsTheSpansEnd_ElseTheEndMessage_NeverBeforeTheStart()
    {
        var day = WorkSeries.DayOf(U("2026-11-19T04:50:00Z"), IanaZones.Find(NewYork)!);
        Assert.Equal((U("2026-11-18T05:00:00Z"), U("2026-11-19T05:00:00Z")), day);

        // The span's end is today, the end message tomorrow: the span's end counts.
        var spanToday = Head(U("2026-11-18T10:00:00Z"), endAt: U("2026-11-19T06:00:00Z"), spanEnd: U("2026-11-18T20:00:00Z"));
        Assert.Equal(U("2026-11-18T20:00:00Z"), WorkSeries.EndOf(spanToday));
        Assert.True(WorkSeries.CompletedIn(spanToday, DeliverableStatuses.Completed, day));
        // The other way round: the end message is today, the span's end yesterday: not today.
        var spanYesterday = Head(U("2026-11-17T10:00:00Z"), endAt: U("2026-11-18T20:00:00Z"), spanEnd: U("2026-11-17T20:00:00Z"));
        Assert.False(WorkSeries.CompletedIn(spanYesterday, DeliverableStatuses.Completed, day));
        // No span's end: the end message.
        Assert.True(WorkSeries.CompletedIn(Head(U("2026-11-18T10:00:00Z"), U("2026-11-18T20:00:00Z"), null), DeliverableStatuses.Completed, day));
        // An end before the start counts where it began (as the chart places it).
        var backwards = Head(U("2026-11-18T10:00:00Z"), endAt: U("2026-11-17T01:00:00Z"), spanEnd: null);
        Assert.Equal(U("2026-11-18T10:00:00Z"), WorkSeries.EndOf(backwards));
        Assert.True(WorkSeries.CompletedIn(backwards, DeliverableStatuses.Completed, day));
        // The day is half open: its start counts, the next midnight does not.
        Assert.True(WorkSeries.CompletedIn(Head(day.Item1.AddHours(-1), day.Item1, null), DeliverableStatuses.Completed, day));
        Assert.False(WorkSeries.CompletedIn(Head(day.Item1, day.Item2, null), DeliverableStatuses.Completed, day));
        // Only completed ones, and only ended ones.
        Assert.False(WorkSeries.CompletedIn(spanToday, DeliverableStatuses.Closed, day));
        Assert.False(WorkSeries.CompletedIn(spanToday, DeliverableStatuses.Expired, day));
        Assert.Null(WorkSeries.EndOf(Head(U("2026-11-18T10:00:00Z"), null, null, ended: false)));
    }

    [Fact]
    public void TheDay_AcrossADstChange_IsThatDaysLocalLength()
    {
        var ny = IanaZones.Find(NewYork)!;
        var (start, next) = WorkSeries.DayOf(U("2026-11-01T12:00:00Z"), ny); // 1 November 2026: clocks go back
        Assert.Equal((U("2026-11-01T04:00:00Z"), U("2026-11-02T05:00:00Z")), (start, next));
        Assert.Equal(TimeSpan.FromHours(25), next - start);
    }
}
