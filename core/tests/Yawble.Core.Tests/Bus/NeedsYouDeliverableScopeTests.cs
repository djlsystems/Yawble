using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A deliverable blocked on the person stays in Needs you, and its Reply works, until that deliverable is answered, moves
/// again or ends: only its own runs, queued or pending instructions and open cards hold it back, never the team's other
/// work. The bell, the lane, system_status and the reply read one rule. Fakes only.
/// </summary>
public class NeedsYouDeliverableScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);

    private static async Task<(TempDb Db, DeliverableExpiryTests.ManualClock Clock, BusEngine Engine)> Start(ScriptedRunner runner)
    {
        var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 4 });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, clock, engine);
    }

    private static async Task Quiet(BusEngine engine) => await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

    /// <summary>A Manager that blocks on each of the first <paramref name="blocks"/> runs and then holds every later run until released.</summary>
    private static ScriptedRunner BlockingManager(int blocks, TaskCompletionSource release, Action? onHeld = null)
    {
        var runs = 0;
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            var n = Interlocked.Increment(ref runs);
            if (n <= blocks)
            {
                await run.BlockedAsync($"ask {n}", ct: ct);
                return RunResult.Ok;
            }
            onHeld?.Invoke();
            await release.Task.WaitAsync(ct);
            return RunResult.Ok;
        });
        return runner;
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task TwoBlockedDeliverables_ReplyToOne_ThenToTheOther_WhileTheManagerRuns()
    {
        var release = Gate();
        var held = 0;
        var runner = BlockingManager(2, release, () => Interlocked.Increment(ref held));
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var a = await engine.PersonTellAsync("Alpha", "Manager", "plan A", ct: Ct);
            await Quiet(engine);
            var b = await engine.PersonTellAsync("Alpha", "Manager", "plan B", ct: Ct);
            await Quiet(engine);
            clock.Advance(NeedsYouRules.ManagerAnswerGrace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Equal([a.Seq, b.Seq], engine.BlockedOnPersonNow().Select(x => x.Deliverable).Order().ToList());

            await engine.ReplyToBlockedAsync("Alpha", a.Seq, "go ahead with A", Ct);
            await Wait.UntilAsync(() => Task.FromResult(Volatile.Read(ref held) >= 1), "the Manager runs on the reply");
            // The Manager is running (in A): B is still waiting on the person and Reply works.
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Equal(b.Seq, Assert.Single(engine.BlockedOnPersonNow()).Deliverable);
            var sent = await engine.ReplyToBlockedAsync("Alpha", b.Seq, "go ahead with B", Ct);
            Assert.Equal(b.Seq, sent.CorrelationId);

            release.SetResult();
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
        }
    }

    [Fact]
    public async Task TheBell_KeepsABlockedDeliverable_WhileTheManagerWorksInAnotherOne()
    {
        var release = Gate();
        var held = 0;
        var runner = BlockingManager(1, release, () => Interlocked.Increment(ref held));
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var a = await engine.PersonTellAsync("Alpha", "Manager", "plan A", ct: Ct);
            await Quiet(engine);
            // Another deliverable starts and the Manager runs in it for good: it must not hide A's ask, shown or not yet.
            var c = await engine.PersonTellAsync("Alpha", "Manager", "plan C", ct: Ct);
            await Wait.UntilAsync(() => Task.FromResult(Volatile.Read(ref held) >= 1), "the Manager runs in C");
            clock.Advance(NeedsYouRules.ManagerAnswerGrace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Equal(a.Seq, Assert.Single(engine.BlockedOnPersonNow()).Deliverable);
            clock.Advance(TimeSpan.FromHours(2));
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Equal(a.Seq, Assert.Single(engine.BlockedOnPersonNow()).Deliverable);
            Assert.NotEqual(a.Seq, c.Seq);
            await engine.ReplyToBlockedAsync("Alpha", a.Seq, "answer", Ct);
            release.SetResult();
            await Quiet(engine);
        }
    }

    [Fact]
    public async Task AnAnsweredAsk_LeavesTheBell_AndDoesNotComeBackWhenTheTeamGoesIdle()
    {
        var release = Gate();
        var runner = BlockingManager(1, release);
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var a = await engine.PersonTellAsync("Alpha", "Manager", "plan A", ct: Ct);
            await Quiet(engine);
            clock.Advance(NeedsYouRules.ManagerAnswerGrace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Single(engine.BlockedOnPersonNow());
            await engine.ReplyToBlockedAsync("Alpha", a.Seq, "answer", Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
            release.SetResult();
            await Quiet(engine);
            clock.Advance(TimeSpan.FromHours(1));
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
            var again = await Assert.ThrowsAsync<BusRefusal>(() => engine.ReplyToBlockedAsync("Alpha", a.Seq, "twice", Ct));
            Assert.Equal("not_blocked", again.Code);
        }
    }

    [Fact]
    public async Task ABlockedCardMovedToDone_EndsTheAsk_AndItDoesNotReturnWhenTheTeamGoesIdle()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync("is it finished?", null, 99, ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var open = true;
            var done = false;
            engine.HasOpenCard = _ => open;
            engine.CardIsDone = card => card == 99 && done;
            var a = await engine.PersonTellAsync("Alpha", "Manager", "plan A", ct: Ct);
            await Quiet(engine);
            clock.Advance(TimeSpan.FromHours(1));
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow()); // the card is open: in motion, and not yet shown
            open = false;
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Single(engine.BlockedOnPersonNow());
            done = true;
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
            var refused = await Assert.ThrowsAsync<BusRefusal>(() => engine.ReplyToBlockedAsync("Alpha", a.Seq, "late", Ct));
            Assert.Equal("not_blocked", refused.Code);
            clock.Advance(TimeSpan.FromHours(3));
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
        }
    }

    [Fact]
    public async Task AShownAsk_StaysWhenAnOpenCardAppearsInItsDeliverable_UntilItIsAnswered()
    {
        var release = Gate();
        var runner = BlockingManager(1, release);
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var a = await engine.PersonTellAsync("Alpha", "Manager", "plan A", ct: Ct);
            await Quiet(engine);
            clock.Advance(NeedsYouRules.ManagerAnswerGrace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Single(engine.BlockedOnPersonNow());
            engine.HasOpenCard = _ => true;
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Single(engine.BlockedOnPersonNow());
            await engine.ReplyToBlockedAsync("Alpha", a.Seq, "answer", Ct);
            release.SetResult();
            await Quiet(engine);
        }
    }

    [Fact]
    public void ABlockedCardThatIsDone_EndsAnAsk_ButNotOneNamingRequests()
    {
        var root = new Message(1, "agent.instruction.Alpha/Manager", "{\"text\":\"plan\"}", MessageTypes.PersonSource, 1, null, 0, T0);
        var blocked = new Message(2, MessageTypes.Blocked, "{\"reason\":\"ok?\",\"card\":5}", "Alpha/Manager", 1, 1, 0, T0);
        Assert.NotNull(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", T0.AddHours(1), null, () => false, null, card => card == 4));
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", T0.AddHours(1), null, () => false, null, card => card == 5));
        // Once shown (its seq is the one shown), activity no longer hides it.
        Assert.NotNull(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", T0.AddHours(1), null, () => true, 2));
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", T0.AddHours(1), null, () => true, 1));
    }
}
