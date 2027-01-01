using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The stall watcher: the dead-end rule and each blocker, the grace period, the nudge cap (2 in 2 hours), the raise to the
/// person (once, and after a nudge whose answering run leaves the same dead end), the stall state the screens read, and a
/// wake whose delivery fails (tried once more, then no wake). The rules are checked as pure functions over threads made
/// here; the engine's side runs over a temp database with a fake clock and a scripted runner. Fakes only.
/// </summary>
public class DeliverableStallWatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    // Years ahead of the wall clock: the engine's own trigger sweep goes by the wall clock and must never fire a test's wake.
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);
    private const string Manager = "Alpha/Manager";
    private const string Dev = "Alpha/Dev";
    private const long D = 100;

    // ------------------------------------------------------------------ threads made by hand

    private sealed class Thread
    {
        private long _seq = D;
        public List<Message> Messages { get; } = [];

        public Thread Add(string type, string source, string payload, DateTimeOffset at)
        {
            Messages.Add(new Message(_seq++, type, payload, source, D, Messages.Count == 0 ? null : Messages[^1].Seq, Messages.Count, at));
            return this;
        }

        public Thread Root(DateTimeOffset at) => Add("agent.instruction." + Manager, MessageTypes.PersonSource, BatchText.InstructionPayload("build it"), at);
        public Thread Tell(DateTimeOffset at) => Add("agent.instruction." + Dev, Manager, BatchText.InstructionPayload("card 1"), at);
        public Thread Handback(DateTimeOffset at) => Add(MessageTypes.Handback, Dev, """{"delivered":"done"}""", at);
        public Thread ManagerEnds(DateTimeOffset at) => Add(MessageTypes.Completed, Manager, """{"runId":1}""", at);
        public Thread ManagerProgress(DateTimeOffset at) => Add(MessageTypes.Progress, Manager, """{"status":"looking"}""", at);
        public Thread Person(DateTimeOffset at) => Add("agent.instruction." + Manager, MessageTypes.PersonSource, BatchText.InstructionPayload("go on"), at);

        public Thread Nudge(DateTimeOffset at) => Add("agent.instruction." + Manager, MessageTypes.HostSource,
            BatchText.InstructionPayload(DeliverableStallRules.NudgeText(D), new JsonObject { [DeliverableStallRules.NudgeMarker] = true }), at);

        public Thread Raise(DateTimeOffset at) => Add(DeliverableStallRules.StalledType, MessageTypes.HostSource,
            $$"""{"team":"Alpha","{{DeliverableStallRules.RaiseMarker}}":true}""", at);
    }

    private static readonly StallFacts Dead = new();

    private static StallDecision Decide(Thread t, StallClock? clock, DateTimeOffset now, StallFacts? facts = null, string? manager = Manager) =>
        DeliverableStallRules.Decide(facts ?? Dead, t.Messages, manager, clock, now, Grace);

    [Fact]
    public void ADeadEnd_IsNudgedOnlyOnceTheGracePeriodHasRunOut_AndOnce()
    {
        var t = new Thread().Root(T0).Tell(T0).Handback(T0).ManagerEnds(T0);

        var first = Decide(t, null, T0);
        Assert.Equal((StallAction.None, new StallClock(T0, T0)), (first.Action, first.Clock));
        var early = Decide(t, first.Clock, T0 + Grace - TimeSpan.FromSeconds(1));
        Assert.Equal((StallAction.None, first.Clock), (early.Action, early.Clock)); // not before the grace runs out
        var due = Decide(t, early.Clock, T0 + Grace);
        Assert.Equal(StallAction.Nudge, due.Action);
        Assert.Equal(new StallClock(T0, T0 + Grace), due.Clock); // the stall keeps its start; a new grace period starts
        Assert.Contains("nudge 1 of 4", due.Why);

        // The nudge is in the thread now; the next check, a minute later, does nothing more.
        t.Nudge(T0 + Grace);
        Assert.Equal(StallAction.None, Decide(t, due.Clock, T0 + Grace + TimeSpan.FromMinutes(1)).Action);
    }

    private static readonly string[] Names =
    [
        "waitsOnPerson", "memberRunning", "runQueued", "pendingAsk", "hostTaskApproval", "hostRun", "scriptRun",
        "wakeDue", "resumeDue", "teamPaused", "noFreeSlot",
    ];

    public static TheoryData<string> BlockerNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Names) data.Add(name);
        return data;
    }

    private static StallFacts With(string blocker) => blocker switch
    {
        "waitsOnPerson" => new StallFacts { WaitsOnPerson = true },
        "memberRunning" => new StallFacts { MemberRunning = true },
        "runQueued" => new StallFacts { RunQueued = true },
        "pendingAsk" => new StallFacts { PendingAsk = true },
        "hostTaskApproval" => new StallFacts { HostTaskApproval = true },
        "hostRun" => new StallFacts { HostRun = true },
        "scriptRun" => new StallFacts { ScriptRun = true },
        "wakeDue" => new StallFacts { WakeDue = true },
        "resumeDue" => new StallFacts { ResumeDue = true },
        "teamPaused" => new StallFacts { TeamPaused = true },
        "noFreeSlot" => new StallFacts { NoFreeSlot = true },
        _ => throw new ArgumentException(blocker),
    };

    [Theory]
    [MemberData(nameof(BlockerNames))]
    public void EachBlocker_KeepsADeliverableOutOfADeadEnd_AndStopsTheStallClock(string blocker)
    {
        var facts = With(blocker);
        Assert.Equal(new[] { blocker }, facts.Blockers());
        Assert.False(facts.DeadEnd);
        Assert.Contains($"{blocker}=yes", facts.Words());

        var t = new Thread().Root(T0).ManagerEnds(T0);
        var d = Decide(t, new StallClock(T0, T0), T0 + TimeSpan.FromHours(1), facts);
        Assert.Equal((StallAction.None, (StallClock?)null), (d.Action, d.Clock));
        Assert.Contains(blocker, d.Why);
    }

    [Fact]
    public void NothingSet_IsADeadEnd_AndTheLogLineNamesEveryCondition()
    {
        Assert.True(Dead.DeadEnd);
        Assert.Empty(Dead.Blockers());
        foreach (var name in Names) Assert.Contains($"{name}=no", Dead.Words());
    }

    [Fact]
    public void AQuestionOrABlockedReport_WaitsOnThePerson_UntilThePersonAnswers()
    {
        var asked = new Thread().Root(T0).Add(MessageTypes.NeedsDecision, Manager, """{"question":"which?"}""", T0);
        Assert.True(DeliverableStallRules.WaitsOnPerson(asked.Messages));
        asked.Add("agent.instruction." + Manager, MessageTypes.PersonSource, BatchText.InstructionPayload("this one"), T0);
        Assert.False(DeliverableStallRules.WaitsOnPerson(asked.Messages));

        var blocked = new Thread().Root(T0).Add(MessageTypes.Blocked, Dev, """{"reason":"needs a host"}""", T0);
        Assert.True(DeliverableStallRules.WaitsOnPerson(blocked.Messages));
        blocked.Person(T0);
        Assert.False(DeliverableStallRules.WaitsOnPerson(blocked.Messages));
    }

    [Fact]
    public void TheCap_IsFourNudgesInTwoHours_ThenTheStallIsRaised_AndAFurtherNudgeComesOnlyAfterTwoHours()
    {
        // Four nudges, each answered by work that moved (a member handed back), then a dead end again.
        var t = new Thread().Root(T0)
            .Nudge(T0).Tell(T0.AddMinutes(1)).Handback(T0.AddMinutes(20))
            .Nudge(T0.AddMinutes(30)).Tell(T0.AddMinutes(31)).Handback(T0.AddMinutes(50))
            .Nudge(T0.AddMinutes(60)).Tell(T0.AddMinutes(61)).Handback(T0.AddMinutes(80))
            .Nudge(T0.AddMinutes(90)).Tell(T0.AddMinutes(91)).Handback(T0.AddMinutes(100)).ManagerEnds(T0.AddMinutes(101));
        var stalled = new StallClock(T0.AddMinutes(101), T0.AddMinutes(101));

        var capped = Decide(t, stalled, T0.AddMinutes(110));
        Assert.Equal(StallAction.Raise, capped.Action);
        Assert.Contains("4 nudges in the last 2h", capped.Why);

        // The first nudge is more than 2 hours old: three in the window, so a nudge again.
        var later = Decide(t, new StallClock(T0.AddMinutes(121), T0.AddMinutes(121)), T0.AddMinutes(126));
        Assert.Equal(StallAction.Nudge, later.Action);
        Assert.Contains("nudge 4 of 4", later.Why);
    }

    [Fact]
    public void ARaise_IsMadeOnce_AndNothingMoreUntilSomethingMoves()
    {
        var t = new Thread().Root(T0).ManagerEnds(T0).Raise(T0.AddMinutes(10));
        foreach (var at in new[] { 11, 60, 600 })
        {
            var d = Decide(t, new StallClock(T0, T0), T0.AddMinutes(at));
            Assert.Equal(StallAction.None, d.Action);
            Assert.Contains("nothing moved since", d.Why);
        }
        Assert.NotNull(DeliverableStallRules.StandingRaise(t.Messages, Manager));

        // The Manager's own progress line and its run's end move nothing.
        t.ManagerProgress(T0.AddMinutes(20)).ManagerEnds(T0.AddMinutes(21));
        Assert.NotNull(DeliverableStallRules.StandingRaise(t.Messages, Manager));

        // The person's word moves it: the raise no longer stands, and a new stall is watched from the start.
        t.Person(T0.AddMinutes(30)).ManagerEnds(T0.AddMinutes(31));
        Assert.Null(DeliverableStallRules.StandingRaise(t.Messages, Manager));
        Assert.Equal(StallAction.None, Decide(t, null, T0.AddMinutes(32)).Action);
    }

    [Fact]
    public void ANudgeWhoseAnsweringRunLeavesTheSameDeadEnd_IsRaisedAtOnce()
    {
        var t = new Thread().Root(T0).ManagerEnds(T0).Nudge(T0.AddMinutes(5)).ManagerProgress(T0.AddMinutes(6)).ManagerEnds(T0.AddMinutes(7));
        var d = Decide(t, null, T0.AddMinutes(7)); // the check at the run's end: no grace period again
        Assert.Equal(StallAction.Raise, d.Action);
        Assert.Contains("left the same dead end", d.Why);

        // Not before the Manager's run ended (the nudge waits for it; that run is queued then, a blocker in any case).
        var waiting = new Thread().Root(T0).ManagerEnds(T0).Nudge(T0.AddMinutes(5));
        Assert.Null(DeliverableStallRules.AnsweredNudge(waiting.Messages, Manager));

        // A run that moved something (told a member, who handed back) is no dead end of the same kind: the usual path.
        var moved = new Thread().Root(T0).ManagerEnds(T0).Nudge(T0.AddMinutes(5)).Tell(T0.AddMinutes(6)).Handback(T0.AddMinutes(9)).ManagerEnds(T0.AddMinutes(10));
        Assert.Equal(StallAction.None, Decide(moved, null, T0.AddMinutes(10)).Action);
        Assert.Equal(StallAction.Nudge, Decide(moved, new StallClock(T0.AddMinutes(10), T0.AddMinutes(10)), T0.AddMinutes(15)).Action);
    }

    [Fact]
    public void ATeamWithNoManager_IsRaisedAfterTheGracePeriod_NotNudged()
    {
        var t = new Thread().Root(T0);
        Assert.Equal(StallAction.None, Decide(t, new StallClock(T0, T0), T0.AddMinutes(4), manager: null).Action);
        Assert.Equal(StallAction.Raise, Decide(t, new StallClock(T0, T0), T0.AddMinutes(5), manager: null).Action);
    }

    [Fact]
    public void TheStallState_SaysSinceWhen_HowManyNudges_AndWhetherRaised()
    {
        var t = new Thread().Root(T0).Nudge(T0.AddMinutes(5)).ManagerEnds(T0.AddMinutes(6)).Raise(T0.AddMinutes(6));
        var s = DeliverableStallRules.StateOf(D, t.Messages, Manager, new StallClock(T0, T0.AddMinutes(5)), T0.AddMinutes(7));
        Assert.Equal(new DeliverableStall(D, T0, 1, T0.AddMinutes(5), true, T0.AddMinutes(6)), s);
        // Two hours on, the nudge has left the cap's window; the raise still stands.
        var later = DeliverableStallRules.StateOf(D, t.Messages, Manager, null, T0.AddHours(3));
        Assert.Equal(new DeliverableStall(D, null, 0, T0.AddMinutes(5), true, T0.AddMinutes(6)), later);
    }

    // ------------------------------------------------------------------ through the engine

    private static async Task<(TempDb Db, DeliverableExpiryTests.ManualClock Clock, BusEngine Engine)> Engine(ScriptedRunner runner,
        bool watch = false, Func<int>? slots = null)
    {
        var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = watch, MaxConcurrentAgents = slots ?? (() => 4) });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, clock, engine);
    }

    private static IReadOnlyList<Message> ThreadOf(TempDb db, long id)
    {
        using var s = db.OpenStore();
        return s.Deliverable(id);
    }

    /// <summary>app.overview through the RPC dispatcher, as the window reads it.</summary>
    private static async Task<JsonNode?> OverviewAsync(BusEngine engine, TempDb db)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        return await rpc.DispatchAsync("app.overview", null, Ct);
    }

    /// <summary>The window's RPC dispatcher over the engine, with the extra alerts (kernel memory, actions) a host adds.</summary>
    private static RpcDispatcher Window(BusEngine engine, TempDb db, Func<IEnumerable<(DateTimeOffset At, string Kind, string Title, string? Team)>>? extra = null, int extraNeeds = 0)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        ui.ExtraAlerts = extra;
        ui.ExtraNeedsYou = () => extraNeeds;
        return new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
    }

    [Fact]
    public async Task ADismissedStall_IsHiddenAndNotCounted_UntilItsFingerprintChanges()
    {
        var (db, clock, engine) = await Engine(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            clock.Advance(Grace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            var rpc = Window(engine, db);

            var alert = Assert.Single((await rpc.DispatchAsync("app.overview", null, Ct))!["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "stalled")!;
            var id = alert["id"]!.GetValue<string>();
            var fingerprint = alert["fingerprint"]!.GetValue<string>();
            Assert.Equal($"{engine.StallRaises().Single().TeamId}/{root.Seq}", id);

            // A changed fingerprint (a new stall of the same deliverable) shows it again.
            await rpc.DispatchAsync("alerts.dismiss", new JsonObject { ["kind"] = "stalled", ["id"] = id, ["fingerprint"] = "an earlier stall" }, Ct);
            var shown = (await rpc.DispatchAsync("app.overview", null, Ct))!.AsObject();
            Assert.Equal(1, shown["needsYou"]!.GetValue<int>());
            Assert.Single(shown["stalls"]!.AsArray());

            await rpc.DispatchAsync("alerts.dismiss", new JsonObject { ["kind"] = "stalled", ["id"] = id, ["fingerprint"] = fingerprint }, Ct);
            var hidden = (await rpc.DispatchAsync("app.overview", null, Ct))!.AsObject();
            Assert.Equal(0, hidden["needsYou"]!.GetValue<int>());
            Assert.Empty(hidden["alerts"]!.AsArray());
            Assert.Empty(hidden["stalls"]!.AsArray());
            Assert.False(hidden["teams"]![0]!["waitingOnYou"]!.GetValue<bool>());
            Assert.Single(engine.StallRaises()); // dismissing is not answering: the stall stays raised
        }
    }

    [Fact]
    public async Task KernelMemoryAndActionAlerts_AreHiddenByAMatchingDismissal_AndShownAgainWhenTheTextChanges()
    {
        var (db, _, engine) = await Engine(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            var title = "Memory is high";
            var at = DateTimeOffset.UtcNow;
            var rpc = Window(engine, db, () =>
            [
                (at, "kernelMemoryWarn", title, null),
                (at, "kernelMemoryHold", "A run waits", null),
                (at, "action", "git: push one", "Alpha"),
                (at, "action", "git: push two", "Alpha"),
            ], extraNeeds: 4);
            JsonObject Overview() => rpc.DispatchAsync("app.overview", null, Ct).GetAwaiter().GetResult()!.AsObject();
            var first = Overview();
            Assert.Equal(4, first["needsYou"]!.GetValue<int>());
            JsonObject Find(JsonObject o, string kind, string? like = null) =>
                o["alerts"]!.AsArray().Select(a => a!.AsObject()).Single(a => a["kind"]!.GetValue<string>() == kind && (like is null || a["title"]!.GetValue<string>().Contains(like)));
            Task Dismiss(JsonObject a, string? fingerprint = null) => rpc.DispatchAsync("alerts.dismiss", new JsonObject
            { ["kind"] = a["kind"]!.GetValue<string>(), ["id"] = a["id"]!.GetValue<string>(), ["fingerprint"] = fingerprint ?? a["fingerprint"]!.GetValue<string>() }, Ct);

            await Dismiss(Find(first, "kernelMemoryWarn"));
            await Dismiss(Find(first, "kernelMemoryHold"));
            await Dismiss(Find(first, "action", "one"));
            var after = Overview();
            Assert.Equal(1, after["needsYou"]!.GetValue<int>()); // action two is its own item
            Assert.Equal(["git: push two"], after["alerts"]!.AsArray().Select(a => a!["title"]!.GetValue<string>()).ToArray());

            // The warning's text changes (a new warning): it shows again.
            await Dismiss(Find(first, "kernelMemoryWarn"), "an older warning");
            var again = Overview();
            Assert.Equal(2, again["needsYou"]!.GetValue<int>());
            Assert.Equal("kernelMemoryWarn", Find(again, "kernelMemoryWarn")["kind"]!.GetValue<string>());
        }
    }

    private static async Task Quiet(BusEngine engine) => await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

    [Fact]
    public async Task ADeadEnd_IsNudgedAfterTheGrace_ThenTheAnsweringRunThatLeavesItIsRaised_Once()
    {
        var (db, clock, engine) = await Engine(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
            await Quiet(engine);

            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct)); // first seen
            var since = clock.Now;
            clock.Advance(Grace - TimeSpan.FromSeconds(1));
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Equal(since, (await engine.StallOfAsync(root.Seq, Ct))!.StalledSince);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(1, await engine.CheckStallsAsync(clock.Now, Ct));

            var nudge = Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);
            Assert.Equal(("agent.instruction.Alpha/Manager", MessageTypes.HostSource), (nudge.Type, nudge.Source));
            Assert.Contains($"Deliverable {root.Seq} has nothing in motion", nudge.Payload);
            await Quiet(engine); // the Manager's run answers the nudge and ends, moving nothing

            Assert.Equal(1, await engine.CheckStallsAsync(clock.Now, Ct));
            var raised = Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsRaise);
            Assert.Equal(MessageTypes.HostSource, raised.Source);
            var entry = Assert.Single(engine.StallRaises());
            Assert.Equal($"Team Alpha: deliverable {root.Seq} stalled", entry.Title);
            Assert.Equal((root.Seq, "Alpha"), (entry.Deliverable, entry.Team));
            var state = (await engine.StallOfAsync(root.Seq, Ct))!;
            Assert.Equal((1, true), (state.Nudges, state.Raised));

            // Never loops: no nudge and no raise more, however long nothing moves.
            foreach (var hours in new[] { 1, 3, 30 })
                Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(hours), Ct));
            Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);
            Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsRaise);

            // app.overview counts it in Needs you and lists it (the bell and the OS notification's newest item).
            var overview = (await OverviewAsync(engine, db))!.AsObject();
            Assert.Equal(1, overview["needsYou"]!.GetValue<int>());
            var alert = Assert.Single(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "stalled")!;
            // The bell names the deliverable and the team shows once beside it (no "Team Alpha: ..." in the title).
            Assert.Equal(("plan the work (stalled)", "Alpha"), (alert["title"]!.GetValue<string>(), alert["team"]!.GetValue<string>()));
            Assert.Equal("stalled", overview["newest"]!["kind"]!.GetValue<string>());
            var listed = Assert.Single(overview["stalls"]!.AsArray())!;
            Assert.Equal((root.Seq, "Alpha"), (WireId.Number(listed["deliverable"]),listed["team"]!.GetValue<string>()));

            // The person's word moves it: the Needs you entry goes.
            await engine.PersonTellAsync("Alpha", "Manager", "carry on", root.Seq, Ct);
            await Quiet(engine);
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Empty(engine.StallRaises());
            Assert.False((await engine.StallOfAsync(root.Seq, Ct))!.Raised);
        }
    }

    [Fact]
    public async Task OnItsOwn_TheWatcherChecksAtTheRunEnd_AndRaisesAfterTheAnsweringRun()
    {
        var (db, clock, engine) = await Engine(new ScriptedRunner(), watch: true);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
            await Quiet(engine);
            await Wait.UntilAsync(async () => (await engine.StallOfAsync(root.Seq, Ct))?.StalledSince is not null, "the stall seen at the run's end");
            clock.Advance(Grace);
            Assert.Equal(1, await engine.CheckStallsAsync(clock.Now, Ct)); // the nudge (the minute timer is the wall clock's)
            await Wait.UntilAsync(() => Task.FromResult(engine.StallRaises().Count == 1), "raised when the answering run ended");
            Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsRaise);
        }
    }

    [Fact]
    public async Task ARunningMember_APausedTeam_AndNoFreeSlot_EachKeepItFromBeingNudged()
    {
        var release = new TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ScriptedRunner().On("Alpha/Dev", (_, _) => release.Task);
        var (db, clock, engine) = await Engine(runner, slots: () => 1);
        using (db)
        await using (engine)
        {
            // A member running: Dev works the deliverable for an hour.
            var root = await engine.PersonTellAsync("Alpha", "Dev", "a long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Dev running");
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(1), Ct));
            Assert.Null((await engine.StallOfAsync(root.Seq, Ct))!.StalledSince);
            release.SetResult(RunResult.Ok);
            await Quiet(engine);

            // The team paused.
            await engine.PauseTeamAsync("Alpha", Ct);
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(1), Ct));
            await engine.ResumeTeamAsync("Alpha", Ct);

            // Every run slot taken by another team.
            var hold = new TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.On("Beta/Ada", (_, _) => hold.Task);
            await engine.CreateTeamAsync("Beta", ct: Ct);
            await engine.AddMemberAsync("Beta", "Ada", ct: Ct);
            await engine.PersonTellAsync("Beta", "Ada", "busy elsewhere", ct: Ct);
            await Wait.UntilAsync(() => runner.AdmittedNames().Contains("Beta/Ada"), "Beta's Ada running"); // by name: Alpha's Manager ran too
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(1), Ct));
            Assert.DoesNotContain(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);

            // The slot frees: then the dead end is seen, and nudged after the grace period (Beta's deliverable too).
            hold.SetResult(RunResult.Ok);
            await Quiet(engine);
            var t = clock.Now.AddHours(2);
            Assert.Equal(0, await engine.CheckStallsAsync(t, Ct));
            Assert.Equal(2, await engine.CheckStallsAsync(t + Grace, Ct));
            Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);
        }
    }

    [Fact]
    public async Task AWakeDueWithinTheGrace_KeepsItFromBeingNudged_ALaterOneDoesNot()
    {
        var (db, clock, engine) = await Engine(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "wait for the build", ct: Ct);
            await Quiet(engine);
            using (var s = db.OpenStore())
                s.AddWake(s.TeamMembers(s.Teams()[0].Id).First(m => m.Role == MemberRole.Manager).Id, root.Seq, clock.Now.AddMinutes(30), "check the build");

            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct)); // due in 30 min: past the grace, a dead end is seen
            Assert.Equal(1, await engine.CheckStallsAsync(clock.Now + Grace, Ct));
            await Quiet(engine);
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddMinutes(26), Ct)); // due within the grace now
            Assert.Null((await engine.StallOfAsync(root.Seq, Ct))!.StalledSince);
        }
    }

    [Fact]
    public async Task TheGraceSetting_IsKept_WithinOneTo240Minutes()
    {
        var (db, _, engine) = await Engine(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            Assert.Equal(5, await engine.StallGraceMinutesAsync(Ct));
            Assert.Equal(15, await engine.SetStallGraceMinutesAsync(15, Ct));
            Assert.Equal(15, await engine.StallGraceMinutesAsync(Ct));
            Assert.Equal("bad_minutes", (await Assert.ThrowsAsync<BusRefusal>(() => engine.SetStallGraceMinutesAsync(0, Ct))).Code);
            Assert.Equal("bad_minutes", (await Assert.ThrowsAsync<BusRefusal>(() => engine.SetStallGraceMinutesAsync(241, Ct))).Code);
            Assert.Equal(5, await engine.SetStallGraceMinutesAsync(null, Ct));
        }
    }

    // ------------------------------------------------------------------ a wake whose delivery fails

    [Fact]
    public void AWakeWhoseDeliveryFails_IsTriedOnceMore_ThenCountsAsNoWake()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        using var store = new BusStore(db.ConnectionString, clock);
        var team = store.CreateTeam("Alpha");
        var manager = store.AddMember(team, "Manager", MemberRole.Manager);
        var root = store.Append(new NewMessage(MessageTypes.Instruction(manager), BatchText.InstructionPayload("plan"), MessageTypes.PersonSource));
        var fails = 0;
        var sweep = new TriggerSweep(store, m =>
            {
                if (m.Source == BusEngine.WakeSource) { fails++; throw new InvalidOperationException("delivery failed"); }
                return store.Append(m);
            }, () => { }, _ => false, _ => { }, repos: null, () => null, () => true);
        store.AddWake(manager.Id, root.Seq, T0.AddMinutes(1), "look again");

        sweep.SweepTriggers(T0.AddMinutes(2));
        Assert.Equal(1, fails);
        Assert.Equal(T0.AddMinutes(1), store.NextWakeIn(root.Seq)); // tried again at the next sweep

        sweep.SweepTriggers(T0.AddMinutes(3));
        Assert.Equal(2, fails);
        Assert.Null(store.NextWakeIn(root.Seq)); // given up: no wake
        Assert.Equal(0, store.OpenWakes(root.Seq));

        sweep.SweepTriggers(T0.AddMinutes(4));
        Assert.Equal(2, fails); // never tried a third time
    }

    [Fact]
    public void AWakeThatFailsOnce_IsDeliveredOnItsSecondTry()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        using var store = new BusStore(db.ConnectionString, clock);
        var team = store.CreateTeam("Alpha");
        var manager = store.AddMember(team, "Manager", MemberRole.Manager);
        var root = store.Append(new NewMessage(MessageTypes.Instruction(manager), BatchText.InstructionPayload("plan"), MessageTypes.PersonSource));
        var tries = 0;
        var sweep = new TriggerSweep(store, m =>
            {
                if (m.Source == BusEngine.WakeSource && ++tries == 1) throw new InvalidOperationException("delivery failed");
                return store.Append(m);
            }, () => { }, _ => false, _ => { }, repos: null, () => null, () => true);
        store.AddWake(manager.Id, root.Seq, T0.AddMinutes(1), "look again");

        sweep.SweepTriggers(T0.AddMinutes(2));
        sweep.SweepTriggers(T0.AddMinutes(3));
        Assert.Equal(2, tries);
        Assert.Null(store.NextWakeIn(root.Seq));
        Assert.Single(store.Deliverable(root.Seq), m => m.Source == BusEngine.WakeSource);
    }
}
