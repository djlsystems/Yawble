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
        async Task<JsonNode?> Call(string method, object? args = null) =>
            await rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct).WaitAsync(Wait.DefaultTimeout, Ct);
        await Call("deliverables.get", new { deliverable = w });

        await rig.WhileTheGateIsHeld(async () =>
        {
            Assert.Equal("Alpha", (await Call("app.overview"))!["teams"]!.AsArray().Single()!["name"]!.GetValue<string>());
            Assert.Equal(2, (await Call("teams.agents", new { teamId = team.Id }))!.AsArray().Count);
            Assert.Equal(2, (await Call("monitor.snapshot"))!.AsArray().Single()!["members"]!.AsArray().Count);
            Assert.Equal(w, (await Call("monitor.messages"))!["end"]!.GetValue<long>());
            Assert.Equal(w, (await Call("deliverables.list", new { state = "open", limit = 1 }))!["deliverables"]!.AsArray().Single()!["id"]!.GetValue<long>());
            Assert.Equal(w, (await Call("deliverables.get", new { deliverable = w }))!["deliverable"]!["id"]!.GetValue<long>());
            Assert.Empty((await Call("goals.list"))!["goals"]!.AsArray());
        });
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

    [Fact]
    public async Task TheDeliverablesAndGoalsReads_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync(ShortWait);
        var open = rig.Tell("Fix the login bug");
        var goal = (await rig.Engine.SaveGoalAsync(null, "Launch", "the first release", Ct)).Goal;
        await rig.Engine.AssignGoalAsync(open, goal.Id, Ct);

        await rig.WhileTheGateIsHeld(async () =>
        {
            var page = await Answer(rig.Engine.DeliverablesPageAsync(null, null, "open", BusEngine.DefaultPageLimit, Ct));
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
        Assert.Equal(BusEngine.DeliverableStatuses.Running, row!.Status);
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
