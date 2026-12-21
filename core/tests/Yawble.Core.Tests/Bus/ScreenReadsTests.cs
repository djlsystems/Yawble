using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The screens' reads do not run under the bus gate: each one answers while something slow holds it, and one that meets
/// a short hold shows the state that hold leaves. And the store's
/// reader, the read-only connection those reads use: it sees what is committed, refuses writes, counts its statements
/// on the store it reads beside, and closes with it. Fakes only: a temp database, a fake clock, and an engine that is
/// never started. The gate is held by a call that stops inside the app.maxConcurrentAgents setting's read, which the
/// run slots' read under the gate and a pump pass with a member queued both make while they hold it.
/// </summary>
public class ScreenReadsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ManualResetEventSlim _inside = new(), _let = new();
        private int _block;

        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusStore Store { get; private set; } = null!;
        public BusEngine Engine { get; private set; } = null!;
        public ScriptedRunner Runner { get; } = new();

        /// <param name="screenGateWait">How long a screen's read waits for the gate (the engine's own default when null).</param>
        public static async Task<Rig> CreateAsync(TimeSpan? screenGateWait = null)
        {
            var rig = new Rig();
            rig.Store = new BusStore(rig.Db.ConnectionString, rig.Clock);
            rig.Engine = new BusEngine(rig.Store, rig.Runner, new BusOptions
            {
                IdleOffer = false,
                ScreenGateWait = screenGateWait ?? new BusOptions().ScreenGateWait,
                MaxConcurrentAgents = () =>
                {
                    // Only the holder stops here: a screen's read of the setting afterwards goes through.
                    if (Interlocked.Exchange(ref rig._block, 0) == 1)
                    {
                        rig._inside.Set();
                        rig._let.Wait(Ct);
                    }
                    return 4;
                },
            });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            return rig;
        }

        /// <summary>The window's calls over this engine, with a board, as the core wires them (fakes for the terminals and credentials).</summary>
        public RpcDispatcher Rpc()
        {
            Engine.Board = new BoardService(new BoardStore(Db.ConnectionString, Clock), Engine);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(Engine, new PolicyStore(Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, Engine), terminals, 16_384);
            return new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        }

        /// <summary>A deliverable started by the person telling Ada something.</summary>
        public long Tell(string text)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + "Alpha/Ada", new JsonObject { ["text"] = text }.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        /// <summary>
        /// Runs <paramref name="reads"/> while a call holds the gate, then lets the call end. A read that waits for
        /// the gate never returns inside <paramref name="reads"/>: its own wait there fails the test.
        /// </summary>
        public async Task WhileTheGateIsHeld(Func<Task> reads)
        {
            var holder = HoldTheGate(() => Engine.RunSlotsAsync(Ct));
            try
            {
                await reads();
                Assert.False(holder.IsCompleted, "the gate was not held to the end of the reads");
            }
            finally
            {
                LetTheGateGo();
            }
            await holder;
        }

        /// <summary>Starts <paramref name="call"/>, which holds the gate where it reads the setting until <see cref="LetTheGateGo"/>.</summary>
        public Task HoldTheGate(Func<Task> call)
        {
            Interlocked.Exchange(ref _block, 1);
            var holder = Task.Run(call, Ct);
            Assert.True(_inside.Wait(Wait.DefaultTimeout, Ct), "the call never took the gate");
            return holder;
        }

        public void LetTheGateGo() => _let.Set();

        public async ValueTask DisposeAsync()
        {
            _let.Set();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    /// <summary>The read's answer; fails when the read is still waiting after the tests' usual wait.</summary>
    private static Task<T> Answer<T>(Task<T> read) => read.WaitAsync(Wait.DefaultTimeout, Ct);

    /// <summary>A screen's read gives up the gate after this long: the held-gate tests wait no longer than they must.</summary>
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task TheOverviewCardsAndMonitorReads_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync(ShortWait);
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();

        await rig.WhileTheGateIsHeld(async () =>
        {
            var overview = await Answer(rig.Engine.TeamsOverviewAsync(Ct));
            Assert.Equal(("Alpha", 2), (overview.Teams.Single().Name, overview.Teams.Single().Members));

            var slots = await Answer(rig.Engine.RunSlotsForScreenAsync(Ct));
            Assert.Equal((0, 4, 0), (slots.Running, slots.Limit, slots.Queued));

            var lease = await Answer(rig.Engine.LeaseSnapshotAsync(Ct));
            Assert.Empty(lease.Holders);

            var cards = await Answer(rig.Engine.AgentCardsForScreenAsync(team.Id, Ct));
            Assert.Equal(["Manager", "Ada"], cards.Select(c => c.Member.Name));
            Assert.All(cards, c => Assert.Equal("idle", c.State));

            var monitor = await Answer(rig.Engine.MonitorSnapshotAsync(Ct));
            Assert.Equal(["Manager", "Ada"], monitor.Single().Cards.Select(c => c.Member.Name));
        });
    }

    [Fact]
    public async Task TheMessageReads_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync(ShortWait);
        var w = rig.Tell("Fix the login bug");
        var report = rig.Store.Append(new NewMessage(MessageTypes.Progress, """{"status":"half way"}""", "Alpha/Ada", w)).Seq;

        await rig.WhileTheGateIsHeld(async () =>
        {
            var (end, page) = await Answer(rig.Engine.MessagesPageAsync(0, 10, Ct));
            Assert.Equal(report, end);
            Assert.Equal([w, report], page.Select(m => m.Seq));

            Assert.Equal([report], (await Answer(rig.Engine.MessagesFromAsync(w, 10, Ct))).Select(m => m.Seq));
            Assert.Equal(report, (await Answer(rig.Engine.LatestReportsAsync("Alpha", Ct)))["Ada"].Seq);
            Assert.Equal([w, report], (await Answer(rig.Engine.RecentTeamMessagesAsync("Alpha", 10, Ct))).Select(m => m.Seq));
            Assert.Equal([w, report], (await Answer(rig.Engine.DeliverableThreadAsync(w, Ct))).Select(m => m.Seq));
            Assert.Empty(await Answer(rig.Engine.LiveActivityAsync(Ct)));
            Assert.Equal(["Manager", "Ada"], (await Answer(rig.Engine.AllMemberRowsForScreenAsync(Ct))).Select(m => m.Name));
        });
    }

    /// <summary>
    /// The calls the window polls, through the real UiRpc: none of them waits for the gate. (The board has read the log
    /// up to its end before the gate is held, as it has between two polls with nothing new.)
    /// </summary>
    [Fact]
    public async Task TheWindowsPolledCalls_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync(ShortWait);
        var rpc = rig.Rpc();
        var w = rig.Tell("Fix the login bug");
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        async Task<JsonNode?> Call(string method, object? args = null)
        {
            try { return await rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct).WaitAsync(Wait.DefaultTimeout, Ct); }
            catch (TimeoutException e) { throw new TimeoutException($"{method} did not answer within {Wait.DefaultTimeout.TotalSeconds:0} s while the gate was held", e); }
        }
        await Call("deliverables.get", new { deliverable = w });

        await rig.WhileTheGateIsHeld(async () =>
        {
            var teamRow = (await Call("app.overview"))!["teams"]!.AsArray().Single()!.AsObject();
            Assert.Equal("Alpha", teamRow["name"]!.GetValue<string>());
            Assert.True(teamRow.ContainsKey("stall") && teamRow["stall"] is null); // the stall watcher's read takes no gate
            Assert.Equal(2, (await Call("teams.agents", new { teamId = team.Id }))!.AsArray().Count);
            Assert.Equal(2, (await Call("monitor.snapshot"))!.AsArray().Single()!["members"]!.AsArray().Count);
            Assert.Equal(w, (await Call("monitor.messages"))!["end"]!.GetValue<long>());
            var listed = (await Call("deliverables.list", new { state = "open", limit = 1 }))!["deliverables"]!.AsArray().Single()!.AsObject();
            Assert.Equal(w, WireId.Number(listed["id"]));
            Assert.True(listed.ContainsKey("stall") && listed["stall"] is null);
            var got = (await Call("deliverables.get", new { deliverable = w }))!["deliverable"]!.AsObject();
            Assert.Equal(w, WireId.Number(got["id"]));
            Assert.True(got.ContainsKey("stall") && got["stall"] is null);
            Assert.Empty((await Call("goals.list"))!["goals"]!.AsArray());
            var listedTeam = (await Call("teams.list"))!.AsArray().Single()!.AsObject();
            Assert.Equal("Alpha", listedTeam["name"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(listedTeam["uid"]?.GetValue<string>()));
            Assert.False(listedTeam["killHeld"]!.GetValue<bool>());
            Assert.False(listedTeam.ContainsKey("id"));
        });
    }

    [Fact]
    public async Task AnActivityLine_OpensWithItsWholeText()
    {
        await using var rig = await Rig.CreateAsync();
        var rpc = rig.Rpc();
        var text = new string('x', 300) + " and the end";
        var seq = rig.Tell(text);
        async Task<JsonNode?> Call(string method, object args) =>
            await rpc.DispatchAsync(method, JsonSerializer.SerializeToNode(args)!.AsObject(), Ct).WaitAsync(Wait.DefaultTimeout, Ct);
        var page = (await rpc.DispatchAsync("monitor.messages", null, Ct).WaitAsync(Wait.DefaultTimeout, Ct))!["messages"]!.AsArray();
        Assert.EndsWith("…", page.Single(r => WireId.Number(r!["seq"]) == seq)!["text"]!.GetValue<string>());
        var row = await Call("monitor.message.get", new { seq });
        Assert.Equal(text, row!["text"]!.GetValue<string>());
        Assert.Equal("Ada", row["member"]!.GetValue<string>());
        Assert.Null(await Call("monitor.message.get", new { seq = seq + 1000 }));
    }

    [Fact]
    public async Task TheScreensCards_AreTheCardsReadUnderTheGate()
    {
        await using var rig = await Rig.CreateAsync();
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        var done = new TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Runner.On("Alpha/Ada", async (run, ct) =>
        {
            await run.LeaseAsync("acquire", "the full test suite", ct);
            return await done.Task.WaitAsync(ct);
        });
        await rig.Engine.PersonTellAsync("Alpha", "Ada", "Fix the login bug", ct: Ct);
        await rig.Engine.PumpPassAsync(Ct);
        await Wait.UntilAsync(async () => (await rig.Engine.LeaseSnapshotAsync(Ct)).Holders.Count == 1, "Ada holds the lease");

        var underTheGate = await rig.Engine.AgentCardsAsync(team.Id, Ct);
        var screen = await rig.Engine.AgentCardsForScreenAsync(team.Id, Ct);
        var monitor = await rig.Engine.MonitorSnapshotAsync(Ct);

        var ada = screen.Single(c => c.Member.Name == "Ada");
        Assert.Equal(("running", "holding", "the full test suite"), (ada.State, ada.Lease, ada.LeaseWhat));
        Assert.NotNull(ada.RunId);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(underTheGate), System.Text.Json.JsonSerializer.Serialize(screen));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(underTheGate), System.Text.Json.JsonSerializer.Serialize(monitor.Single().Cards));
        Assert.Equal(1, (await rig.Engine.TeamsOverviewAsync(Ct)).Teams.Single().Running);
        Assert.Equal((await rig.Engine.RunSlotsAsync(Ct)).Running, (await rig.Engine.RunSlotsForScreenAsync(Ct)).Running);
        done.SetResult(RunResult.Ok);
    }

    /// <summary>
    /// The board, a team's questions and deliverables, a member's terminal banner and the cloud dashboard's summary: each
    /// is read again and again while it is shown, and none waits for the gate. (The board's projector has read the log
    /// up to its end before the gate is held, as it has between two polls with nothing new.)
    /// </summary>
    [Fact]
    public async Task TheBoardTheQuestionsTheTeamsDeliverablesAndTheCloudSummary_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync(ShortWait);
        var rpc = rig.Rpc();
        var board = rig.Engine.Board!;
        var w = rig.Tell("Fix the login bug");
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        var ada = (await rig.Engine.AllMemberRowsAsync(Ct)).Single(m => m.Name == "Ada");
        async Task<JsonNode?> Call(string method, object? args = null)
        {
            try { return await rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct).WaitAsync(Wait.DefaultTimeout, Ct); }
            catch (TimeoutException e) { throw new TimeoutException($"{method} did not answer within {Wait.DefaultTimeout.TotalSeconds:0} s while the gate was held", e); }
        }
        await board.DispatchAsync("board.list", null, Ct);
        var summary = new AppOrgSummarySource(rig.Engine, board.Store, null, null, null, null, () => null, Start, rig.Clock);

        await rig.WhileTheGateIsHeld(async () =>
        {
            var listed = await board.DispatchAsync("board.list", null, Ct).WaitAsync(Wait.DefaultTimeout, Ct);
            Assert.Equal("Alpha", listed!["teams"]!.AsArray().Single()!["name"]!.GetValue<string>());
            Assert.Empty((await Call("bus.decisions", new { teamId = team.Id }))!.AsArray());
            Assert.Equal(w, (await Call("bus.deliverables", new { teamId = team.Id }))!.AsArray().Single()!["id"] is { } shownId ? WireId.Number(shownId) : -1);
            Assert.Equal(ada.Id, (await Call("terminal.banner", new { memberId = ada.Id }))!["memberId"]!.GetValue<long>());

            Assert.Equal("Alpha", (await Answer(rig.Engine.TeamsForScreenAsync(Ct))).Single().Name);
            Assert.Empty(await Answer(rig.Engine.OpenDecisionsForScreenAsync("Alpha", Ct)));
            Assert.Empty(await Answer(rig.Engine.ExpiryWarningsForScreenAsync("Alpha", Ct)));
            Assert.Empty(await Answer(rig.Engine.ScriptMemberIdsForScreenAsync(Ct)));
            Assert.Equal([w], (await Answer(rig.Engine.DeliverablesForScreenAsync("Alpha", 30, Ct))).Select(d => d.Id));

            var facts = await Answer(summary.ReadAsync(Ct));
            Assert.Equal(("Alpha", 2), (facts.Teams.Single().Name, facts.Teams.Single().Agents.Count));
            Assert.Equal([w], facts.Deliverables.Select(d => d.Id));
            Assert.Equal(4, facts.Computer.SlotsTotal);
        });
    }

    /// <summary>
    /// What those screens read is what the same reads answer under the gate: with a deliverable that waits on the
    /// person's answer and was warned of its expiry, and another whose owner runs and holds the heavy-work lease.
    /// </summary>
    [Fact]
    public async Task TheScreensTeamsQuestionsAndDeliverables_AreTheOnesReadUnderTheGate()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Rpc(); // with a board: each deliverable carries its time
        var done = new TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        rig.Runner.On("Alpha/Ada", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                await run.NeedsDecisionAsync("MIT or Apache?", ct);
                return RunResult.Ok;
            }
            await run.LeaseAsync("acquire", "the full test suite", ct);
            return await done.Task.WaitAsync(ct);
        });
        async Task<bool> Quiet()
        {
            await rig.Engine.PumpPassAsync(Ct);
            return await rig.Engine.IsQuiescentAsync(Ct);
        }

        // The first deliverable: Ada asks the person and stops; two days on it is warned that it expires tomorrow.
        var asked = await rig.Engine.PersonTellAsync("Alpha", "Ada", "Pick the licence", ct: Ct);
        await Wait.UntilAsync(Quiet, "Ada's question, and the team quiet again");
        rig.Clock.Advance(TimeSpan.FromDays(2) + TimeSpan.FromMinutes(1));
        await rig.Engine.SweepExpiryAsync(rig.Clock.Now, Ct);
        // The second: Ada runs it and holds the lease.
        var running = await rig.Engine.PersonTellAsync("Alpha", "Ada", "Fix the login bug", ct: Ct);
        await rig.Engine.PumpPassAsync(Ct);
        await Wait.UntilAsync(async () => (await rig.Engine.LeaseSnapshotAsync(Ct)).Holders.Count == 1, "Ada holds the lease");
        rig.Clock.Advance(TimeSpan.FromMinutes(3));

        static string Json<T>(T value) => JsonSerializer.Serialize(value);
        var underTheGate = await rig.Engine.DeliverablesAsync("Alpha", 30, Ct);
        Assert.Equal([running.Seq, asked.Seq], underTheGate.Select(d => d.Id));
        Assert.Equal(["Ada is running"], underTheGate[0].Busy);
        Assert.NotNull(underTheGate[0].Time);
        Assert.Equal((DeliverableIdleness.WarningText(asked.Seq, underTheGate[1].Question!.Value), true), (underTheGate[1].ExpiryWarning, underTheGate[1].ExpiresAt is not null));
        Assert.Equal(Json(underTheGate), Json(await rig.Engine.DeliverablesForScreenAsync("Alpha", 30, Ct)));
        Assert.Equal(Json(await rig.Engine.DeliverablesAsync("Alpha", 1, Ct, time: false)), Json(await rig.Engine.DeliverablesForScreenAsync("Alpha", 1, Ct, time: false)));

        var warnings = await rig.Engine.ExpiryWarningsAsync("Alpha", Ct);
        Assert.Equal([asked.Seq], warnings.Keys);
        Assert.Equal(Json(warnings), Json(await rig.Engine.ExpiryWarningsForScreenAsync("Alpha", Ct)));

        var questions = await rig.Engine.OpenDecisionsAsync("Alpha", Ct);
        Assert.Equal(asked.Seq, questions.Single().CorrelationId);
        Assert.Equal(Json(questions), Json(await rig.Engine.OpenDecisionsForScreenAsync("Alpha", Ct)));

        var teams = await rig.Engine.TeamsAsync(Ct);
        Assert.Equal((1, 1), (teams.Single().Running, teams.Single().Waiting));
        Assert.Equal(Json(teams), Json(await rig.Engine.TeamsForScreenAsync(Ct)));
        Assert.Equal(Json(await rig.Engine.ScriptMemberIdsAsync(Ct)), Json(await rig.Engine.ScriptMemberIdsForScreenAsync(Ct)));

        await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DeliverablesForScreenAsync("Nobody", 30, Ct)); // as under the gate
        done.SetResult(RunResult.Ok);
    }

    [Fact]
    public async Task TheDeliverablesAndGoalsReads_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync(ShortWait);
        var open = rig.Tell("Fix the login bug");
        var goal = (await rig.Engine.SaveGoalAsync(null, "Launch", "the first release", Ct)).Goal;
        await rig.Engine.AssignGoalAsync(open, goal.Id, Ct);

        await rig.WhileTheGateIsHeld(async () =>
        {
            var page = await Answer(rig.Engine.DeliverablesPageAsync(null, null, "open", BusScreens.DefaultPageLimit, Ct));
            Assert.Equal([open], page.Rows.Select(r => r.Summary.Id));
            Assert.Equal(rig.Clock.Now, page.Now);

            var row = await Answer(rig.Engine.DeliverableRowAsync(open, Ct));
            Assert.Equal("Fix the login bug", row!.Summary.Title);

            var goals = await Answer(rig.Engine.GoalsOverviewAsync(Ct));
            Assert.Equal([open], goals.Goals.Single().Deliverables);

            var (assigned, byId) = await Answer(rig.Engine.DeliverableGoalsAsync(Ct));
            Assert.Equal(goal.Id, assigned[open]);
            Assert.Equal("Launch", byId[goal.Id].Name);
        });
    }

    [Fact]
    public async Task AScreenRead_ThatMeetsAShortHold_ShowsTheStateTheHoldLeaves()
    {
        await using var rig = await Rig.CreateAsync(screenGateWait: Wait.DefaultTimeout);
        var done = new TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Runner.On("Alpha/Ada", (_, ct) => done.Task.WaitAsync(ct));
        var w = (await rig.Engine.PersonTellAsync("Alpha", "Ada", "Fix the login bug", ct: Ct)).Seq;

        // The pass that admits Ada's run holds the gate; the read asked meanwhile waits for it and sees the run.
        var holder = rig.HoldTheGate(() => rig.Engine.PumpPassAsync(Ct));
        var read = Task.Run(() => rig.Engine.DeliverableRowAsync(w, Ct), Ct);
        await Task.Delay(100, Ct);
        Assert.False(read.IsCompleted, "the read did not wait for the gate");
        rig.LetTheGateGo();
        await holder;

        var row = await Answer(read);
        Assert.Equal(DeliverableStatuses.Running, row!.Status);
        Assert.Equal(["running"], row.Members.Select(m => m.State));
        done.SetResult(RunResult.Ok);
    }

    [Fact]
    public async Task AScreenRead_SeesAChangeTheCallerAwaited()
    {
        await using var rig = await Rig.CreateAsync();
        var w = rig.Tell("Write the release notes");
        Assert.Equal("idle", (await rig.Engine.DeliverableRowAsync(w, Ct))!.Status);

        await rig.Engine.CloseDeliverableAsync("Alpha", w, "not needed", Ct);

        Assert.Equal("closed", (await rig.Engine.DeliverableRowAsync(w, Ct))!.Status);
    }

    [Fact]
    public void TheReader_SeesWhatIsCommitted_RefusesWrites_AndCountsOnItsStore()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(Start);
        using var store = new BusStore(db.ConnectionString, clock);
        var reader = store.Reader()!;
        Assert.Same(reader, store.Reader());
        Assert.Same(clock, reader.Clock);

        var team = store.CreateTeam("Alpha");
        Assert.Equal(team, reader.Teams().Single().Id);

        // One read of the reader is one state of the database: a commit made during it shows in the next read.
        reader.InTransaction(() =>
        {
            Assert.Single(reader.Teams());
            store.CreateTeam("Beta");
            Assert.Single(reader.Teams());
        });
        Assert.Equal(2, reader.Teams().Count);

        Assert.Throws<SqliteException>(() => reader.CreateTeam("Gamma"));
        Assert.Equal(2, store.Teams().Count);

        var statements = new List<string>();
        store.Statement = statements.Add;
        var before = store.Queries;
        reader.Teams();
        store.Statement = null;
        Assert.Equal(1, store.Queries - before);
        Assert.Single(statements);
    }

    [Fact]
    public void TheReader_ClosesWithItsStore()
    {
        using var db = new TempDb();
        var store = new BusStore(db.ConnectionString);
        Assert.Empty(store.Reader()!.Teams());
        store.Dispose();

        // An open connection keeps the file: on Windows the delete fails while one is open.
        File.Delete(db.Path);
        Assert.False(File.Exists(db.Path));
    }
}
