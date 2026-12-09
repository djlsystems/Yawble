using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Triggers;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A member's run that ends without a hand-back while it waits in the heavy-work lease's queue, or with a wake_me set,
/// does not wake the Manager: the queued one goes back on the member's own queue once and runs when a lease place frees;
/// the one with a wake comes back at its wake. Any other end without a hand-back still wakes the Manager. Fake runners only.
/// </summary>
public class LeaseQueuedRunEndTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusEngine Engine { get; private set; } = null!;
        public ScriptedRunner Runner { get; private set; } = null!;

        public static async Task<Rig> StartAsync(ScriptedRunner runner)
        {
            var rig = new Rig { Runner = runner };
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString, rig.Clock), runner,
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 8 });
            rig.Engine.TriggerClock = () => rig.Clock.Now;
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            return rig;
        }

        public int Runs(string name)
        {
            lock (Runner.Admitted) return Runner.Admitted.Count(r => r.Member.Name == name);
        }

        public int ManagerRuns()
        {
            lock (Runner.Admitted) return Runner.Admitted.Count(r => r.Member.Role == MemberRole.Manager);
        }

        public IReadOnlyList<Message> Ends(long deliverable, string member)
        {
            using var s = Db.OpenStore();
            return [.. s.Deliverable(deliverable).Where(m => m.Type == MessageTypes.Completed && m.Source == "Alpha/" + member)];
        }

        public int Unstarted(string member)
        {
            using var s = Db.OpenStore();
            return s.Pending("Alpha/" + member, started: false).Count;
        }

        public Task Quiet() => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "the bus to go quiet");

        /// <summary>Some pump passes, so anything that would be queued or admitted has been.</summary>
        public async Task Passes()
        {
            for (var i = 0; i < 3; i++) await Engine.PumpPassAsync(Ct);
            await Task.Delay(300, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static JsonObject Payload(Message m) => JsonNode.Parse(m.Payload)!.AsObject();

    [Fact]
    public async Task EndedQueuedForTheLease_NoManagerRun_PutBackOnce_RunsWhenAPlaceFrees()
    {
        var boHolds = new TaskCompletionSource();
        var boRelease = new TaskCompletionSource();
        var boEnd = new TaskCompletionSource();
        string? adaSecondLease = null;
        var runner = new ScriptedRunner()
            .On("Alpha/Bo", async (run, ct) =>
            {
                await run.LeaseAsync("acquire", "full build", ct);
                boHolds.TrySetResult();
                await boRelease.Task.WaitAsync(ct);
                await run.LeaseAsync("release", null, ct);
                await boEnd.Task.WaitAsync(ct);
                await run.HandbackAsync("built", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) =>
            {
                var answer = await run.LeaseAsync("acquire", "tests", ct);
                if (answer.StartsWith("queued", StringComparison.Ordinal)) return RunResult.Ok; // ends its turn while queued
                adaSecondLease = answer;
                await run.LeaseAsync("release", null, ct);
                await run.HandbackAsync("tested", ct);
                return RunResult.Ok;
            });
        await using var rig = await Rig.StartAsync(runner);

        await rig.Engine.PersonTellAsync("Alpha", "Bo", "build it", ct: Ct);
        await boHolds.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "test it", ct: Ct);
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 1, "Ada's run ending queued");
        await rig.Passes();

        // No Manager run; the row says why; the instruction is back on Ada's queue, held while Bo holds the lease.
        var end = Assert.Single(rig.Ends(ada.CorrelationId, "Ada"));
        Assert.Equal(WakeManagerPolicy.QueuedForLease, Payload(end)["managerNotWoken"]!.GetValue<string>());
        Assert.Equal([ada.Seq], WakeManagerPolicy.RequeuedOf(end));
        Assert.False(Payload(end)["handedBack"]!.GetValue<bool>());
        Assert.True(WakeManagerPolicy.PassesOver(end));
        Assert.Equal(0, rig.ManagerRuns());
        Assert.Equal(1, rig.Runs("Ada"));
        Assert.Equal(1, rig.Unstarted("Ada"));

        // Bo gives the lease back: Ada runs again, gets it at once, with no Manager run in between.
        boRelease.SetResult();
        await Wait.UntilAsync(() => rig.Runs("Ada") == 2, "Ada's run when the lease place frees");
        await Wait.UntilAsync(() => adaSecondLease is not null, "Ada's second acquire");
        Assert.StartsWith("ok: you hold", adaSecondLease);
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 2, "Ada's second run ending");
        Assert.Null(Payload(rig.Ends(ada.CorrelationId, "Ada")[1])["managerNotWoken"]?.GetValue<string>());

        boEnd.SetResult();
        await rig.Quiet();
        Assert.Equal(2, rig.Runs("Ada")); // put back once: never a third run
        using var s = rig.Db.OpenStore();
        Assert.Single(s.Deliverable(ada.CorrelationId), m => m.Type == MessageTypes.Completed && WakeManagerPolicy.NotWokenOf(m) is not null);
    }

    [Fact]
    public async Task PutBackWorkThatEndsQueuedAgain_WakesTheManager_AndIsNotPutBackTwice()
    {
        var boHolds = new TaskCompletionSource();
        var boRelease = new TaskCompletionSource();
        var adaSecond = new TaskCompletionSource();
        var boAgain = new TaskCompletionSource();
        var boEnd = new TaskCompletionSource();
        var adaRuns = 0;
        var runner = new ScriptedRunner()
            .On("Alpha/Bo", async (run, ct) =>
            {
                await run.LeaseAsync("acquire", "full build", ct);
                boHolds.TrySetResult();
                await boRelease.Task.WaitAsync(ct);
                await run.LeaseAsync("release", null, ct);
                await adaSecond.Task.WaitAsync(ct);
                await run.LeaseAsync("acquire", "full build again", ct); // takes it back before Ada asks
                boAgain.TrySetResult();
                await boEnd.Task.WaitAsync(ct);
                await run.HandbackAsync("built", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) =>
            {
                if (Interlocked.Increment(ref adaRuns) == 2)
                {
                    adaSecond.TrySetResult();
                    await boAgain.Task.WaitAsync(ct);
                }
                await run.LeaseAsync("acquire", "tests", ct); // queued both times
                return RunResult.Ok;
            });
        await using var rig = await Rig.StartAsync(runner);

        await rig.Engine.PersonTellAsync("Alpha", "Bo", "build it", ct: Ct);
        await boHolds.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "test it", ct: Ct);
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 1, "Ada's first run ending queued");
        boRelease.SetResult();
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 2, "Ada's second run ending queued");

        // The second end is an ordinary one: the Manager is woken, and nothing goes back on Ada's queue.
        var second = rig.Ends(ada.CorrelationId, "Ada")[1];
        Assert.Null(WakeManagerPolicy.NotWokenOf(second));
        Assert.Empty(WakeManagerPolicy.RequeuedOf(second));
        await Wait.UntilAsync(() => rig.ManagerRuns() >= 1, "the Manager's run for Ada's second end");
        RunContext manager;
        lock (runner.Admitted) manager = runner.Admitted.First(r => r.Member.Role == MemberRole.Manager);
        Assert.Contains(manager.Items, i => i.Seq == second.Seq);
        Assert.DoesNotContain(manager.Items, i => i.Seq == rig.Ends(ada.CorrelationId, "Ada")[0].Seq);

        boEnd.SetResult();
        await rig.Quiet();
        Assert.Equal(2, rig.Runs("Ada"));
        Assert.Equal(0, rig.Unstarted("Ada"));
    }

    [Fact]
    public async Task EndedWithAWakeSet_NoManagerRun_TheMemberRunsAtItsWake()
    {
        var runs = 0;
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                await run.WakeMeAsync(60, "check the build again", ct);
                return RunResult.Ok;
            }
            await run.HandbackAsync("checked", ct);
            return RunResult.Ok;
        });
        await using var rig = await Rig.StartAsync(runner);

        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "watch the build", ct: Ct);
        await rig.Quiet();
        await rig.Passes();
        var end = Assert.Single(rig.Ends(ada.CorrelationId, "Ada"));
        Assert.Equal(WakeManagerPolicy.WakeDue, WakeManagerPolicy.NotWokenOf(end));
        Assert.NotNull(Payload(end)["wake"]);
        Assert.Null(Payload(end)["requeued"]);
        Assert.Equal(0, rig.ManagerRuns());
        Assert.Equal(1, rig.Runs("Ada"));

        rig.Clock.Advance(TimeSpan.FromMinutes(61));
        await Wait.UntilAsync(() => rig.Runs("Ada") == 2, "Ada's run at its wake");
        await Wait.UntilAsync(() => rig.ManagerRuns() == 1, "the Manager's run for Ada's hand-back");
        await rig.Quiet();
        Assert.Equal(1, rig.ManagerRuns());
    }

    [Fact]
    public async Task APlainEndWithoutAHandBack_WakesTheManagerAsBefore()
    {
        var runner = new ScriptedRunner().On("Alpha/Ada", (_, _) => Task.FromResult(RunResult.Ok));
        await using var rig = await Rig.StartAsync(runner);

        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "look at it", ct: Ct);
        await Wait.UntilAsync(() => rig.ManagerRuns() == 1, "the Manager's run");
        await rig.Quiet();
        var end = Assert.Single(rig.Ends(ada.CorrelationId, "Ada"));
        Assert.Null(WakeManagerPolicy.NotWokenOf(end));
        Assert.Null(Payload(end)["managerNotWoken"]?.GetValue<string>());
        Assert.False(WakeManagerPolicy.PassesOver(end));
        Assert.Equal(1, rig.Runs("Ada"));
    }

    [Fact]
    public async Task ABlockedReportWhileQueued_WakesTheManager()
    {
        var boHolds = new TaskCompletionSource();
        var boEnd = new TaskCompletionSource();
        var runner = new ScriptedRunner()
            .On("Alpha/Bo", async (run, ct) =>
            {
                await run.LeaseAsync("acquire", "full build", ct);
                boHolds.TrySetResult();
                await boEnd.Task.WaitAsync(ct);
                await run.HandbackAsync("built", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) =>
            {
                await run.LeaseAsync("acquire", "tests", ct);
                await run.BlockedAsync("needs a host", ct: ct);
                return RunResult.Ok;
            });
        await using var rig = await Rig.StartAsync(runner);

        await rig.Engine.PersonTellAsync("Alpha", "Bo", "build it", ct: Ct);
        await boHolds.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "test it", ct: Ct);
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 1, "Ada's run ending");
        Assert.Null(WakeManagerPolicy.NotWokenOf(rig.Ends(ada.CorrelationId, "Ada")[0]));
        Assert.Equal(0, rig.Unstarted("Ada"));
        boEnd.SetResult();
        await rig.Quiet();
        Assert.Equal(1, rig.Runs("Ada"));
    }

    [Fact]
    public void PassesOver_TriggerChoicesAsBefore_AndTheNotWokenReasons()
    {
        static Message Row(string type, JsonObject payload) =>
            new(1, type, payload.ToJsonString(), "Alpha/Ada", 1, 1, 1, Start);

        Assert.True(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["wakeManager"] = WakeManagerPolicy.OnHandbackOrFailure })));
        Assert.True(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["wakeManager"] = WakeManagerPolicy.Never })));
        Assert.True(WakeManagerPolicy.PassesOver(Row(MessageTypes.Failed, new() { ["wakeManager"] = WakeManagerPolicy.Never })));
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Failed, new() { ["wakeManager"] = WakeManagerPolicy.OnHandbackOrFailure })));
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["wakeManager"] = WakeManagerPolicy.Always })));
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["runId"] = 3 })));

        Assert.True(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["managerNotWoken"] = "queuedForLease" })));
        Assert.True(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["managerNotWoken"] = "wakeDue" })));
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["managerNotWoken"] = null })));
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Completed, new() { ["managerNotWoken"] = "something else" })));
        // A failed run always wakes the Manager, whatever its row says.
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Failed, new() { ["managerNotWoken"] = "queuedForLease" })));
        Assert.False(WakeManagerPolicy.PassesOver(Row(MessageTypes.Handback, new() { ["managerNotWoken"] = "queuedForLease" })));
        Assert.False(WakeManagerPolicy.PassesOver(new Message(1, MessageTypes.Completed, "not json", "Alpha/Ada", 1, 1, 1, Start)));

        Assert.Equal([7L, 9L], WakeManagerPolicy.RequeuedOf(Row(MessageTypes.Completed, new() { ["managerNotWoken"] = "queuedForLease", ["requeued"] = new JsonArray(7, 9) })));
        Assert.Empty(WakeManagerPolicy.RequeuedOf(Row(MessageTypes.Completed, new() { ["managerNotWoken"] = "wakeDue", ["requeued"] = new JsonArray(7) })));
    }

    [Fact]
    public async Task TheStallWatcher_CountsAPutBackMemberAndAWakeSetAsInMotion()
    {
        var runs = 0;
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            var answer = await run.LeaseAsync("acquire", "tests", ct);
            if (Interlocked.Increment(ref runs) == 1) return RunResult.Ok; // ends queued
            Assert.StartsWith("ok: you hold", answer);
            await run.WakeMeAsync(240, "look again", ct); // ends with a wake far past the grace period
            return RunResult.Ok;
        });
        await using var rig = await Rig.StartAsync(runner);
        MemberRef bo;
        using (var s = rig.Db.OpenStore()) bo = s.AllMembers().Single(m => m.Name == "Bo");
        Assert.True((await rig.Engine.ScriptLeaseAcquireAsync(bo, 7, "nightly build", ct: Ct)).Held); // a script holds the lease, no run

        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "test it", ct: Ct);
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 1, "Ada's run ending queued");
        await rig.Passes();
        Assert.Equal(0, rig.ManagerRuns());

        // Nothing runs; Ada's work waits on her queue for the lease: not stalled, however long.
        for (var i = 0; i < 3; i++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(30));
            Assert.Equal(0, await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct));
            Assert.Null((await rig.Engine.StallOfAsync(ada.CorrelationId, Ct))?.StalledSince);
        }
        Assert.Equal(1, rig.Runs("Ada"));

        // The script gives the lease back: Ada runs, ends with a wake four hours off, and the wake keeps it in motion.
        await rig.Engine.ScriptLeaseReleaseAsync(7);
        await Wait.UntilAsync(() => rig.Ends(ada.CorrelationId, "Ada").Count == 2, "Ada's run ending with a wake");
        await rig.Quiet();
        Assert.Equal(WakeManagerPolicy.WakeDue, WakeManagerPolicy.NotWokenOf(rig.Ends(ada.CorrelationId, "Ada")[1]));
        Assert.Equal(0, rig.ManagerRuns());
        // The checks are timed from the wake's own due time (set from the real clock, not the rig's).
        var due = DueOfAdasWake(rig, ada.CorrelationId);
        foreach (var at in new[] { due.AddHours(-3), due.AddHours(-1), due, due + DeliverableStallRules.DefaultGrace })
        {
            Assert.Equal(0, await rig.Engine.CheckStallsAsync(at, Ct));
            Assert.Null((await rig.Engine.StallOfAsync(ada.CorrelationId, Ct))?.StalledSince);
        }
    }

    private static DateTimeOffset DueOfAdasWake(Rig rig, long deliverable)
    {
        using var s = rig.Db.OpenStore();
        return s.NextWakeOf(s.AllMembers().Single(m => m.Name == "Ada").Id, deliverable)!.DueAt;
    }

    [Fact]
    public async Task AWakeInAnotherDeliverable_APlainEndWakesTheManager_AndIsNotInMotion()
    {
        var runs = 0;
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                await run.WakeMeAsync(10080, "weekly look at the nightly build", ct);
                await run.HandbackAsync("watching it weekly", ct);
            }
            return RunResult.Ok; // the second run, in another deliverable, ends with no hand-back
        });
        await using var rig = await Rig.StartAsync(runner);

        var a = await rig.Engine.PersonTellAsync("Alpha", "Ada", "watch the nightly build", ct: Ct);
        await Wait.UntilAsync(() => rig.ManagerRuns() == 1, "the Manager's run for the hand-back in A");
        await rig.Quiet();
        var b = await rig.Engine.PersonTellAsync("Alpha", "Ada", "fix the login page", ct: Ct);
        await Wait.UntilAsync(() => rig.ManagerRuns() == 2, "the Manager's run for the plain end in B");
        await rig.Quiet();

        var end = Assert.Single(rig.Ends(b.CorrelationId, "Ada"));
        Assert.Null(WakeManagerPolicy.NotWokenOf(end));
        Assert.Null(Payload(end)["wake"]);
        Assert.False(WakeManagerPolicy.PassesOver(end));
        RunContext manager;
        lock (runner.Admitted) manager = runner.Admitted.Where(r => r.Member.Role == MemberRole.Manager).Last();
        Assert.Contains(manager.Items, i => i.Seq == end.Seq);

        // A's wake keeps A in motion; it does not keep B: B is seen at a dead end, then nudged after the grace period.
        var t = rig.Clock.Now.AddMinutes(30);
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(t, Ct));
        Assert.NotNull((await rig.Engine.StallOfAsync(b.CorrelationId, Ct))!.StalledSince);
        Assert.Null((await rig.Engine.StallOfAsync(a.CorrelationId, Ct))!.StalledSince);
        Assert.Equal(1, await rig.Engine.CheckStallsAsync(t + DeliverableStallRules.DefaultGrace, Ct));
        Assert.Null((await rig.Engine.StallOfAsync(a.CorrelationId, Ct))!.StalledSince);
    }

    [Fact]
    public async Task AWakeInTheDeliverable_KeepsItInMotionOnlyUntilDuePlusTheGrace()
    {
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            await run.WakeMeAsync(60, "check the build again", ct);
            return RunResult.Ok;
        });
        await using var rig = await Rig.StartAsync(runner);

        var ada = await rig.Engine.PersonTellAsync("Alpha", "Ada", "watch the build", ct: Ct);
        await rig.Quiet();
        await rig.Passes();
        Assert.Equal(WakeManagerPolicy.WakeDue, WakeManagerPolicy.NotWokenOf(Assert.Single(rig.Ends(ada.CorrelationId, "Ada"))));
        Assert.Equal(0, rig.ManagerRuns());

        // The checks are given their own time, from the wake's due time; the bus clock stays put, so the wake never fires
        // (as when its delivery is lost).
        var due = DueOfAdasWake(rig, ada.CorrelationId);
        var grace = DeliverableStallRules.DefaultGrace;
        foreach (var at in new[] { due.AddMinutes(-50), due, due + grace })
        {
            Assert.Equal(0, await rig.Engine.CheckStallsAsync(at, Ct));
            Assert.Null((await rig.Engine.StallOfAsync(ada.CorrelationId, Ct))!.StalledSince);
        }

        // Past due plus the grace and nothing has happened: a dead end again, nudged after the grace period.
        var past = due + grace + TimeSpan.FromMinutes(1);
        Assert.Equal(0, await rig.Engine.CheckStallsAsync(past, Ct));
        Assert.NotNull((await rig.Engine.StallOfAsync(ada.CorrelationId, Ct))!.StalledSince);
        Assert.Equal(1, await rig.Engine.CheckStallsAsync(past + grace, Ct));
        Assert.Equal(1, rig.Runs("Ada"));
    }
}
