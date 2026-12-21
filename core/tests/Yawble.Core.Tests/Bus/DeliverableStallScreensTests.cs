using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// What the screens and the Concierge show of a stalled deliverable: deliverables.list and deliverables.get carry stall { stalledSince, nudges, raised } and app.overview's team rows stall { deliverable, stalledSince, nudges,
/// raised, count }, null while it is not stalled (before the grace runs out too) and again once something moves; the
/// Concierge's team_list, team_status and team_deliverables say "stalled". Over a temp database, a fake clock and a scripted
/// runner, through the real UiRpc. Fakes only.
/// </summary>
public class DeliverableStallScreensTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    // Years ahead of the wall clock: the engine's own trigger sweep goes by the wall clock and must never fire a test's wake.
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(T0);
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public long TeamId { get; private set; }

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString, rig.Clock), new ScriptedRunner(),
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 4 });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
            await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            rig.TeamId = (await rig.Engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            return rig;
        }

        public async Task<JsonObject> Call(string method, object? args = null) =>
            (await Rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct))!.AsObject();

        public Task Quiet() => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "quiet");

        /// <summary>The stall field of deliverable <paramref name="d"/> in each read that carries it: deliverables.list and deliverables.get.</summary>
        public async Task<JsonNode?[]> DeliverableStalls(long d)
        {
            var list = (await Call("deliverables.list", new { state = "all" }))["deliverables"]!.AsArray().Single(r => WireId.Number(r!["id"]) == d)!.AsObject();
            var get = (await Call("deliverables.get", new { deliverable = d }))["deliverable"]!.AsObject();
            foreach (var row in new[] { list, get }) Assert.True(row.ContainsKey("stall"), "the stall key is always sent");
            return [list["stall"], get["stall"]];
        }

        /// <summary>The stall field of a team's row in app.overview.</summary>
        public async Task<JsonNode?> TeamStall(string team)
        {
            var row = (await Call("app.overview"))["teams"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == team)!.AsObject();
            Assert.True(row.ContainsKey("stall"), "the stall key is always sent");
            return row["stall"];
        }

        public async Task<string> Tool(string name, string? team = "Alpha")
        {
            var tools = new ConciergeTools(Engine, new ConciergeStore(Db.ConnectionString), (_, _, _) => Task.FromResult<JsonNode?>(null), () => null, "c1", Clock, null, false,
                new ConciergeTurn("c1", byPerson: true, remote: false));
            var args = new JsonObject();
            if (team is not null) args["team"] = team;
            var (text, error) = await tools.CallToolAsync(name, args, Ct);
            Assert.False(error, text);
            return text;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    [Fact]
    public async Task TheStallField_IsNullUntilNudged_ThenSaysSinceWhenAndHowManyNudges_ThenRaised_ThenNullOnceItMoves()
    {
        await using var rig = await Rig.CreateAsync();
        var root = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct)).Seq;
        await rig.Quiet();

        // Not seen yet, then seen within the grace period: not shown as stalled.
        Assert.All(await rig.DeliverableStalls(root), Assert.Null);
        Assert.Null(await rig.TeamStall("Alpha"));
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        var since = rig.Clock.Now;
        Assert.All(await rig.DeliverableStalls(root), Assert.Null);
        Assert.Null(await rig.TeamStall("Alpha"));
        Assert.Empty(rig.Engine.StallsNow());

        // The grace runs out: its Manager is nudged, and every read says so.
        rig.Clock.Advance(Grace);
        Assert.Equal(1, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        var nudged = new JsonObject { ["stalledSince"] = Iso(since), ["nudges"] = 1, ["raised"] = false }.ToJsonString();
        Assert.All(await rig.DeliverableStalls(root), s => Assert.Equal(nudged, s!.ToJsonString()));
        var team = (await rig.TeamStall("Alpha"))!.AsObject();
        Assert.Equal((root, Iso(since), 1, false, 1),
            (team["deliverable"]!.GetValue<long>(), team["stalledSince"]!.GetValue<string>(), team["nudges"]!.GetValue<int>(), team["raised"]!.GetValue<bool>(), team["count"]!.GetValue<int>()));
        Assert.Null(await rig.TeamStall("Beta")); // another team's row is not touched

        // The Manager's run answers the nudge and leaves the same dead end: raised.
        await rig.Quiet();
        Assert.Equal(1, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        Assert.All(await rig.DeliverableStalls(root), s => Assert.True(s!["raised"]!.GetValue<bool>()));
        Assert.True((await rig.TeamStall("Alpha"))!["raised"]!.GetValue<bool>());
        Assert.Equal(Iso(since), (await rig.TeamStall("Alpha"))!["stalledSince"]!.GetValue<string>());

        // The person's word moves it: null again everywhere.
        await rig.Engine.PersonTellAsync("Alpha", "Manager", "carry on", root, Ct);
        await rig.Quiet();
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        Assert.All(await rig.DeliverableStalls(root), Assert.Null);
        Assert.Null(await rig.TeamStall("Alpha"));
    }

    [Fact]
    public async Task ATeamRow_ShowsItsDeliverableStalledLongest_AndHowManyAre()
    {
        await using var rig = await Rig.CreateAsync();
        var first = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "the first", ct: Ct)).Seq;
        await rig.Quiet();
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        var since = rig.Clock.Now;
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        var second = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "the second", ct: Ct)).Seq;
        await rig.Quiet();
        // The second is first seen now; no check saw the team in motion between, so the first keeps its start.
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        rig.Clock.Advance(Grace);
        Assert.Equal(2, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));

        var team = (await rig.TeamStall("Alpha"))!.AsObject();
        Assert.Equal((first, Iso(since), 2), (team["deliverable"]!.GetValue<long>(), team["stalledSince"]!.GetValue<string>(), team["count"]!.GetValue<int>()));
        Assert.Equal([first, second], rig.Engine.StallsNow().Keys.Order());
    }

    [Fact]
    public async Task TheConcierge_SaysStalled_InTeamListTeamStatusAndTeamDeliverables_OnlyWhileItIs()
    {
        using var zone = Yawble.Core.Concierge.ConciergeTime.Use(TimeZoneInfo.Utc);
        await using var rig = await Rig.CreateAsync();
        var root = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct)).Seq;
        await rig.Quiet();
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        var since = rig.Clock.Now;

        // Within the grace: nothing says stalled.
        Assert.DoesNotContain("stalled", await rig.Tool("team_list", team: null));
        Assert.DoesNotContain("stalled", await rig.Tool("team_status"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stalled", await rig.Tool("team_deliverables"));

        rig.Clock.Advance(Grace);
        Assert.Equal(1, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        var words = $"stalled since {Yawble.Core.Concierge.ConciergeTime.Text(since, TimeZoneInfo.Utc)}, nudged automatically (1 time in the last 2h)";

        var list = (await rig.Tool("team_list", team: null)).Split('\n');
        Assert.Contains($"; stalled: #{root} {words}", Assert.Single(list, l => l.StartsWith("- Alpha:", StringComparison.Ordinal)));
        Assert.DoesNotContain("stalled", Assert.Single(list, l => l.StartsWith("- Beta:", StringComparison.Ordinal)));

        var status = await rig.Tool("team_status");
        Assert.Contains("Stalled deliverables (nothing running, queued or waiting on the person;", status);
        Assert.Contains($"- deliverable {root}: {words}", status);

        var deliverables = await rig.Tool("team_deliverables");
        Assert.StartsWith($"#{root} [stalled] plan the work", deliverables);
        Assert.Contains($" - {words}", deliverables);

        // Raised: the Concierge says so too.
        await rig.Quiet();
        Assert.Equal(1, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        Assert.Contains($"- deliverable {root}: {words}, raised to the person (Needs you)", await rig.Tool("team_status"));

        // Something moves: no more "stalled".
        await rig.Engine.PersonTellAsync("Alpha", "Manager", "carry on", root, Ct);
        await rig.Quiet();
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
        Assert.DoesNotContain("stalled", await rig.Tool("team_list", team: null));
        Assert.DoesNotContain("Stalled", await rig.Tool("team_status"));
        Assert.DoesNotContain("[stalled]", await rig.Tool("team_deliverables"));
    }

    [Fact]
    public void TheWords_SayNoNudge_WhenRaisedWithoutOne_AndCountSeveral()
    {
        using var zone = Yawble.Core.Concierge.ConciergeTime.Use(TimeZoneInfo.Utc);
        Assert.Equal("stalled since 2031-03-04 21:45 (UTC), raised to the person (Needs you)",
            new DeliverableStall(1, T0, 0, null, true, T0.AddMinutes(5)).Words());
        Assert.Equal("stalled since 2031-03-04 21:45 (UTC), nudged automatically (2 times in the last 2h)",
            new DeliverableStall(1, T0, 2, T0.AddMinutes(10), false, null).Words());
        // After a restart the stall's first sight is lost: since the raise, else since the last nudge.
        Assert.Equal(T0.AddMinutes(5), new DeliverableStall(1, null, 1, T0, true, T0.AddMinutes(5)).Since);
        Assert.Equal(T0, new DeliverableStall(1, null, 1, T0, false, null).Since);
    }

    [Fact]
    public void Shown_NeedsANudgeWithNothingMovedSince_OrAStandingRaise()
    {
        const string manager = "Alpha/Manager";
        var at = T0;
        var thread = new List<Message>();
        void Add(string type, string source, string payload) =>
            thread.Add(new Message(100 + thread.Count, type, payload, source, 100, thread.Count == 0 ? null : thread[^1].Seq, thread.Count, at = at.AddMinutes(1)));
        Add("agent.instruction." + manager, MessageTypes.PersonSource, BatchText.InstructionPayload("build it"));
        var quiet = new DeliverableStall(100, T0, 0, null, false, null);
        Assert.False(DeliverableStallRules.Shown(quiet, thread, manager)); // within the grace: no nudge yet

        Add("agent.instruction." + manager, MessageTypes.HostSource,
            BatchText.InstructionPayload(DeliverableStallRules.NudgeText(100), new JsonObject { [DeliverableStallRules.NudgeMarker] = true }));
        var nudged = quiet with { Nudges = 1 };
        Assert.True(DeliverableStallRules.Shown(nudged, thread, manager));
        Add(MessageTypes.Completed, manager, """{"runId":1}"""); // its run only reported back
        Assert.True(DeliverableStallRules.Shown(nudged, thread, manager));
        Add("agent.instruction." + manager, MessageTypes.PersonSource, BatchText.InstructionPayload("go on")); // the person moved it
        Assert.False(DeliverableStallRules.Shown(nudged, thread, manager));
        Assert.True(DeliverableStallRules.Shown(nudged with { Raised = true }, thread, manager));
    }
}
