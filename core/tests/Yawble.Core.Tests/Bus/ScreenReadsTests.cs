using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The screens' reads do not run under the bus gate: each one answers while something slow holds it, and one that meets
/// a short hold shows the state that hold leaves. And the store's
/// reader, the read-only connection those reads use: it sees what is committed, refuses writes, counts its statements
/// on the store it reads beside, and closes with it. Fakes only: a temp database, a fake clock, and an engine that is
/// never started. The gate is held by a pump pass that stops inside the app.heavyWorkAtOnce setting's read, which the
/// pass makes under the gate.
/// </summary>
public class ScreenReadsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ManualResetEventSlim _inside = new(), _let = new();
        private volatile bool _block;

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
                HeavyWorkAtOnce = () =>
                {
                    if (rig._block)
                    {
                        rig._inside.Set();
                        rig._let.Wait(Ct);
                    }
                    return 1;
                },
            });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            return rig;
        }

        /// <summary>A deliverable started by the person telling Ada something.</summary>
        public long Tell(string text)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + "Alpha/Ada", new JsonObject { ["text"] = text }.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        /// <summary>
        /// Runs <paramref name="reads"/> while a pump pass holds the gate, then lets the pass end. A read that waits for
        /// the gate never returns inside <paramref name="reads"/>: its own wait there fails the test.
        /// </summary>
        public async Task WhileTheGateIsHeld(Func<Task> reads)
        {
            var holder = HoldTheGate();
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

        /// <summary>A pump pass that holds the gate at its first step until <see cref="LetTheGateGo"/>, then does its work.</summary>
        public Task HoldTheGate()
        {
            _block = true;
            var holder = Task.Run(() => Engine.PumpPassAsync(Ct), Ct);
            Assert.True(_inside.Wait(Wait.DefaultTimeout, Ct), "the pump pass never took the gate");
            return holder;
        }

        public void LetTheGateGo()
        {
            _block = false;
            _let.Set();
        }

        public async ValueTask DisposeAsync()
        {
            _let.Set();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    /// <summary>The read's answer; fails when the read is still waiting after the tests' usual wait.</summary>
    private static Task<T> Answer<T>(Task<T> read) => read.WaitAsync(Wait.DefaultTimeout, Ct);

    [Fact]
    public async Task TheDeliverablesAndGoalsReads_Answer_WhileTheGateIsHeld()
    {
        await using var rig = await Rig.CreateAsync();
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
        var holder = rig.HoldTheGate();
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
