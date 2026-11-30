using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// The "read again" events (teams.changed, overview.changed): a burst of changes is one event at once and one more
/// when the interval ends, each kind on its own; the bus raises teams.changed for every hold of its gate that changes
/// what a screen shows and for none that only reads; a call that changes something raises both and a read raises
/// none; app.overview says whether the core sends them; and none of them writes a row to the audit log. Fakes only:
/// a clock whose timers fire when the test moves it, a temp database, a fake runner.
/// </summary>
public class ChangeEventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    /// <summary>A clock that stands still until the test moves it; a timer fires inside <see cref="Advance"/>.</summary>
    private sealed class StepClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<StepTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_lock) return _ticks; }
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new StepTimer(this, callback, state);
            lock (_lock) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<StepTimer> due;
            lock (_lock)
            {
                _ticks += by.Ticks;
                due = [.. _timers.Where(t => t.DueAt is { } at && at <= _ticks)];
                foreach (var t in due) t.DueAt = null;
            }
            foreach (var t in due) t.Fire();
        }

        private sealed class StepTimer(StepClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long? DueAt;
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._lock) DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._ticks + dueTime.Ticks;
                return true;
            }
            public void Dispose() { lock (clock._lock) { DueAt = null; clock._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    private static (ChangeEvents Changes, StepClock Clock, List<string> Published) Kit()
    {
        var clock = new StepClock();
        var published = new List<string>();
        return (new ChangeEvents(name => { lock (published) published.Add(name); }, clock, Interval), clock, published);
    }

    [Fact]
    public void TheFirstChange_IsPublishedAtOnce()
    {
        var (changes, _, published) = Kit();
        using var _1 = changes;
        changes.Teams();
        Assert.Equal(["teams.changed"], published);
    }

    [Fact]
    public void ABurst_IsOneEventAtOnce_AndOneMoreWhenTheIntervalEnds()
    {
        var (changes, clock, published) = Kit();
        using var _1 = changes;
        for (var i = 0; i < 200; i++) changes.Teams();
        Assert.Equal(["teams.changed"], published);

        // Not before the interval has passed...
        clock.Advance(Interval - TimeSpan.FromMilliseconds(1));
        for (var i = 0; i < 200; i++) changes.Teams();
        Assert.Single(published);
        // ...then the rest of the burst as one event,
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(["teams.changed", "teams.changed"], published);
        // and nothing more while nothing changes.
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(2, published.Count);
    }

    [Fact]
    public void AChangeAfterAQuietInterval_IsPublishedAtOnceAgain()
    {
        var (changes, clock, published) = Kit();
        using var _1 = changes;
        changes.Overview();
        clock.Advance(Interval);
        changes.Overview();
        Assert.Equal(["overview.changed", "overview.changed"], published);
    }

    [Fact]
    public void ALongBurst_IsAtMostOneEventPerInterval()
    {
        var (changes, clock, published) = Kit();
        using var _1 = changes;
        // Ten seconds of a change every 10 ms.
        for (var i = 0; i < 1000; i++)
        {
            changes.Teams();
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }
        Assert.InRange(published.Count, 19, 21);
    }

    [Fact]
    public void TheTwoKinds_AreCountedApart()
    {
        var (changes, clock, published) = Kit();
        using var _1 = changes;
        changes.Teams();
        changes.Teams();
        changes.Overview(); // its own first: at once, though teams.changed waits
        Assert.Equal(["teams.changed", "overview.changed"], published);
        clock.Advance(Interval);
        Assert.Equal(["teams.changed", "overview.changed", "teams.changed"], published);
    }

    [Fact]
    public void AfterDispose_NothingIsPublished()
    {
        var (changes, clock, published) = Kit();
        changes.Teams();
        changes.Teams(); // waits for the timer
        changes.Dispose();
        clock.Advance(TimeSpan.FromSeconds(5));
        changes.Teams();
        Assert.Single(published);
    }

    // ------------------------------------------------------------------ the bus

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public ScriptedRunner Runner { get; } = new();
        private int _changes;

        /// <summary>How often the engine said "a screen shows something else" since the last <see cref="Reset"/>.</summary>
        public int Changes => Volatile.Read(ref _changes);
        public void Reset() => Volatile.Write(ref _changes, 0);

        public static async Task<Rig> CreateAsync(bool started = true)
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), rig.Runner,
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(50), IdleOffer = false });
            rig.Engine.ScreensChanged = () => Interlocked.Increment(ref rig._changes);
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            if (started) await rig.Engine.StartAsync(Ct);
            return rig;
        }

        /// <summary>Runs <paramref name="change"/> and waits until the engine has said so at least once.</summary>
        public async Task Raises(string what, Func<Task> change)
        {
            Reset();
            await change();
            await Wait.UntilAsync(() => Changes > 0, $"teams.changed after {what}", Soon);
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task TheScreensReads_AndAnIdlePumpPass_RaiseNothing()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        rig.Reset();

        for (var i = 0; i < 3; i++)
        {
            await rig.Engine.TeamsOverviewAsync(Ct);
            await rig.Engine.AgentCardsForScreenAsync(team.Id, Ct);
            await rig.Engine.AgentCardsAsync(team.Id, Ct);
            await rig.Engine.MonitorSnapshotAsync(Ct);
            await rig.Engine.RunSlotsForScreenAsync(Ct);
            await rig.Engine.LeaseSnapshotAsync(Ct);
            await rig.Engine.AllMemberRowsAsync(Ct);
            await rig.Engine.PumpPassAsync(Ct);
        }

        Assert.Equal(0, rig.Changes);
    }

    [Fact]
    public async Task AMessage_ATeamPausedResumedAndArchived_AMemberAdded_EachRaiseIt()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        await rig.Engine.PauseTeamAsync("Alpha", Ct); // paused: the tell below starts no run

        await rig.Raises("a message", () => rig.Engine.PersonTellAsync("Alpha", "Ada", "hello", ct: Ct));
        await rig.Raises("a team resumed", () => rig.Engine.ResumeTeamAsync("Alpha", Ct));
        await rig.Raises("a team paused", () => rig.Engine.PauseTeamAsync("Alpha", Ct));
        await rig.Raises("a member added", () => rig.Engine.AddMemberAsync("Alpha", "Bo", ct: Ct));
        await rig.Raises("a team created", () => rig.Engine.CreateTeamAsync("Beta", ct: Ct));
        await rig.Raises("a team archived", () => rig.Engine.ArchiveTeamAsync("Beta", Ct));
    }

    [Fact]
    public async Task ARunStarting_TheLeaseTaken_AndTheRunEnding_EachRaiseIt()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeLease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Runner.On("Alpha/Ada", async (run, ct) =>
        {
            started.TrySetResult();
            await takeLease.Task.WaitAsync(ct);
            await run.LeaseAsync("acquire", "the full test suite", ct);
            leased.TrySetResult();
            await end.Task.WaitAsync(ct);
            return RunResult.Ok;
        });
        await rig.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);

        // The pass that admits the run.
        await rig.Raises("a run starting", async () =>
        {
            await rig.Engine.PumpPassAsync(Ct);
            await started.Task.WaitAsync(Soon, Ct);
        });
        Assert.Equal(1, (await rig.Engine.RunSlotsForScreenAsync(Ct)).Running);

        // A read between the changes raises nothing.
        rig.Reset();
        await rig.Engine.MonitorSnapshotAsync(Ct);
        await rig.Engine.PumpPassAsync(Ct);
        Assert.Equal(0, rig.Changes);

        // The lease is in memory only: no row changes, the view does.
        await rig.Raises("the lease taken", async () =>
        {
            takeLease.TrySetResult();
            await leased.Task.WaitAsync(Soon, Ct);
        });

        rig.Reset();
        end.TrySetResult();
        await Wait.UntilAsync(async () => (await rig.Engine.RunSlotsForScreenAsync(Ct)).Running == 0, "the run ended", Soon);
        Assert.True(rig.Changes > 0, "a run ending raises teams.changed");
    }

    [Fact]
    public async Task AnInteractiveSession_OpeningAndClosing_EachRaiseIt()
    {
        await using var rig = await Rig.CreateAsync();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await rig.Raises("a session opening", async () =>
        {
            await rig.Engine.RequestSessionAsync("Alpha", "Ada", async ct =>
            {
                opened.TrySetResult();
                await close.Task.WaitAsync(ct);
            }, Ct);
            await opened.Task.WaitAsync(Soon, Ct);
        });

        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        rig.Reset();
        close.TrySetResult();
        await Wait.UntilAsync(async () => !(await rig.Engine.AgentCardsForScreenAsync(team.Id, Ct)).Single(c => c.Member.Name == "Ada").Interactive, "the session closed", Soon);
        Assert.True(rig.Changes > 0, "a session closing raises teams.changed");
    }

    [Fact]
    public async Task ABurstOfMessages_IsOneEventAtOnce_AndOneWhenTheIntervalEnds()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        await rig.Engine.PauseTeamAsync("Alpha", Ct);
        var (changes, clock, published) = Kit();
        using var _1 = changes;
        rig.Engine.ScreensChanged = changes.Teams;

        for (var i = 0; i < 40; i++) await rig.Engine.PersonTellAsync("Alpha", "Ada", $"message {i}", ct: Ct);
        Assert.Equal(["teams.changed"], published);
        clock.Advance(Interval);
        Assert.Equal(["teams.changed", "teams.changed"], published);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(2, published.Count);
    }

    // ------------------------------------------------------------------ the calls, the audit log, app.overview

    private static RpcDispatcher Rpc(Rig rig, AuditLog? audit, Action<UiRpc>? setUp = null)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
        setUp?.Invoke(ui);
        return new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui, audit: audit);
    }

    private static long AuditRows(TempDb db)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM audit_log;";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task ACallThatChangesSomething_RaisesTheHook_AndAReadDoesNot()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        var rpc = Rpc(rig, new AuditLog(rig.Db.ConnectionString));
        var raised = 0;
        rpc.Changed = () => raised++;
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        var teamId = new JsonObject { ["teamId"] = team.Id };

        // The screens' polls.
        foreach (var read in new[] { "app.overview", "monitor.snapshot", "teams.list" })
            await rpc.DispatchAsAsync(Actor.Window, read, null, Ct);
        await rpc.DispatchAsAsync(Actor.Window, "teams.agents", teamId.DeepClone().AsObject(), Ct);
        await rpc.DispatchAsAsync(Actor.Window, "deliverables.list", new JsonObject { ["state"] = "open" }, Ct);
        Assert.Equal(0, raised);

        await rpc.DispatchAsAsync(Actor.Window, "teams.pause", teamId.DeepClone().AsObject(), Ct);
        Assert.Equal(1, raised);

        // A change that is refused may have changed something on its way: it raises the hook too.
        await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsAsync(Actor.Window, "teams.pause", new JsonObject { ["teamId"] = 987654 }, Ct));
        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task TheEvents_WriteNoRowToTheAuditLog()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        var events = new AppEvents();
        var received = new List<string>();
        using var subscription = events.Subscribe(message =>
        {
            lock (received) received.Add(message["event"]!.GetValue<string>());
            return Task.CompletedTask;
        });
        using var changes = new ChangeEvents(name => events.Publish(name, null), interval: TimeSpan.FromMilliseconds(20));
        rig.Engine.ScreensChanged = changes.Teams;
        var rpc = Rpc(rig, new AuditLog(rig.Db.ConnectionString));
        rpc.Changed = () => { changes.Teams(); changes.Overview(); };
        await rig.Engine.PauseTeamAsync("Alpha", Ct);
        var before = AuditRows(rig.Db);

        // Changes that come from the bus and from outside it, with no call of the person's.
        for (var i = 0; i < 10; i++) await rig.Engine.PersonTellAsync("Alpha", "Ada", $"message {i}", ct: Ct);
        changes.Overview();
        await Wait.UntilAsync(() => { lock (received) return received.Contains("teams.changed") && received.Contains("overview.changed"); },
            "both events reach a subscriber", Soon);
        Assert.Equal(before, AuditRows(rig.Db));

        // A call of the person's that changes something writes its own row, and the events it raises add none.
        var team = (await rig.Engine.TeamsAsync(Ct)).Single();
        await rpc.DispatchAsAsync(Actor.Window, "teams.resume", new JsonObject { ["teamId"] = team.Id }, Ct);
        await Task.Delay(100, Ct); // the interval's own event has gone out too
        Assert.Equal(before + 1, AuditRows(rig.Db));
    }

    [Fact]
    public async Task TheEvents_CarryNoData()
    {
        var events = new AppEvents();
        var received = new List<JsonObject>();
        using var subscription = events.Subscribe(message =>
        {
            lock (received) received.Add(message);
            return Task.CompletedTask;
        });
        using var changes = new ChangeEvents(name => events.Publish(name, null));
        changes.Teams();
        changes.Overview();
        await Wait.UntilAsync(() => { lock (received) return received.Count == 2; }, "both events arrive", Soon);
        lock (received)
        {
            Assert.All(received, m => Assert.Null(m["data"]));
            Assert.Equal(["teams.changed", "overview.changed"], received.Select(m => m["event"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task AppOverview_SaysChangeEvents_OnlyWhenTheCoreSendsThem()
    {
        await using var rig = await Rig.CreateAsync(started: false);
        var without = (await Rpc(rig, null).DispatchAsync("app.overview", null, Ct))!.AsObject();
        Assert.False(without.ContainsKey("changeEvents"));

        var with = (await Rpc(rig, null, ui => ui.ChangeEvents = true).DispatchAsync("app.overview", null, Ct))!.AsObject();
        Assert.True(with["changeEvents"]!.GetValue<bool>());
    }
}
