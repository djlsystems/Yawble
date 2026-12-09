using Yawble.Core.Bus;
using Yawble.Core.Triggers;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A wake_me a member set in one deliverable must not stop the Manager being woken for a plain end without a hand-back
/// in another deliverable, nor hide that other deliverable from the stall watcher.
/// </summary>
public class WakeInOtherDeliverableReproTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AWakeInAnotherDeliverable_DoesNotSilenceAPlainEnd()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(Start);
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
        await using var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 8 });
        engine.TriggerClock = () => clock.Now;
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);

        await engine.PersonTellAsync("Alpha", "Ada", "watch the nightly build", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "the first deliverable to go quiet");
        var b = await engine.PersonTellAsync("Alpha", "Ada", "fix the login page", ct: Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref runs) == 2, "Ada's run in the second deliverable");
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "the bus to go quiet");

        Message end;
        using (var s = db.OpenStore())
            end = Assert.Single(s.Deliverable(b.CorrelationId), m => m.Type == MessageTypes.Completed && m.Source == "Alpha/Ada");
        int managerRunsWithEnd;
        lock (runner.Admitted)
            managerRunsWithEnd = runner.Admitted.Count(r => r.Member.Role == MemberRole.Manager && r.Items.Any(i => i.Seq == end.Seq));

        var notWoken = WakeManagerPolicy.NotWokenOf(end);
        clock.Advance(TimeSpan.FromHours(3));
        await engine.CheckStallsAsync(clock.Now, Ct);
        var stall = await engine.StallOfAsync(b.CorrelationId, Ct);

        Assert.True(notWoken is null && managerRunsWithEnd == 1,
            $"plain end in deliverable {b.CorrelationId}: managerNotWoken={notWoken ?? "null"}, Manager runs given the end={managerRunsWithEnd}; " +
            $"stalledSince after 3 h={stall?.StalledSince?.ToString("O") ?? "null"}");
    }
}
