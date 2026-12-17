using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Policy;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A Manager's own block, with no request ids, waits the grace while its deliverable has an open card or a member run
/// running or queued, and rings once nothing is in motion; a block naming pending requests rings at once. Through the
/// engine's stall watcher: fakes only (a temp database, a fake clock, a scripted runner).
/// </summary>
public class ManagerBlockGraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);

    private static async Task<(TempDb Db, DeliverableExpiryTests.ManualClock Clock, BusEngine Engine)> Start(ScriptedRunner runner, int slots = 4)
    {
        var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => slots });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, clock, engine);
    }

    private static async Task Quiet(BusEngine engine) => await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

    private static async Task Check(BusEngine engine, DeliverableExpiryTests.ManualClock clock, int minutesAfterBlock)
    {
        clock.Now = T0.AddMinutes(minutesAfterBlock);
        await engine.CheckStallsAsync(clock.Now, Ct);
    }

    [Fact]
    public async Task ABlockWithAnOpenCard_WaitsTheGrace_ThenRingsOnceTheCardIsDone()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync("pick the vendor", ct: ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var open = true;
            engine.HasOpenCard = _ => open;
            await engine.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
            await Quiet(engine);
            foreach (var minutes in new[] { 0, 14, 16, 120 })
            {
                await Check(engine, clock, minutes);
                Assert.Empty(engine.BlockedOnPersonNow());
            }
            open = false;
            await Check(engine, clock, 120);
            Assert.Equal("pick the vendor", Assert.Single(engine.BlockedOnPersonNow()).Ask);
        }
    }

    [Fact]
    public async Task ABlockWithAMemberRunning_WaitsTheGrace_ThenRingsOnceNothingRuns()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wakes = 0;
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            if (Interlocked.Increment(ref wakes) > 1) return RunResult.Ok; // woken again by Dev's end: nothing more to say
            await run.TellAsync("Dev", "build it", ct);
            await run.BlockedAsync("pick the vendor", ct: ct);
            return RunResult.Ok;
        });
        runner.On("Alpha/Dev", async (run, ct) =>
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await Wait.UntilAsync(() => runner.Admitted.Any(r => r.Member.Qualified == "Alpha/Manager"), "the Manager ran");
            await Task.Delay(200, Ct); // the Manager's block is published before its run ends
            foreach (var minutes in new[] { 0, 14, 16, 120 })
            {
                await Check(engine, clock, minutes);
                Assert.Empty(engine.BlockedOnPersonNow());
            }
            gate.SetResult();
            await Quiet(engine);
            await Check(engine, clock, 120);
            Assert.Equal("pick the vendor", Assert.Single(engine.BlockedOnPersonNow()).Ask);
        }
    }

    [Fact]
    public async Task ABlockWithAMemberRunQueued_WaitsTheGrace()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wakes = 0;
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            if (Interlocked.Increment(ref wakes) > 1) return RunResult.Ok; // woken again by Dev's end: nothing more to say
            await run.TellAsync("Dev", "build it", ct);
            await run.BlockedAsync("pick the vendor", ct: ct);
            started.TrySetResult();
            await gate.Task.WaitAsync(ct); // the one slot is the Manager's; Dev's run waits in the queue
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner, slots: 1);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await Check(engine, clock, 20);
            Assert.Empty(engine.BlockedOnPersonNow());
            gate.SetResult();
            await Quiet(engine);
            await Check(engine, clock, 20);
            Assert.Single(engine.BlockedOnPersonNow());
        }
    }

    [Fact]
    public async Task ABlockNamingAPendingRequest_RingsAtOnce_EvenWithAnOpenCard()
    {
        var requestId = "";
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync("approve the folder", null, null, [requestId], ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var layouts = new MemberLayouts(@"C:\Users\pat\AppData\Local\Yawble\data", @"C:\Program Files\Yawble", @"C:\Users\pat");
            var asks = new FolderAskService(db.ConnectionString, new PolicyStore(db.ConnectionString),
                async (memberId, ct) =>
                {
                    var everyone = await engine.AllMemberRowsAsync(ct);
                    return layouts.For(everyone.First(m => m.Id == memberId), everyone);
                },
                (_, _) => Task.FromResult<IReadOnlyList<string>>([]), (_, _, _, _, _) => Task.CompletedTask, exists: _ => true);
            engine.FolderAsks = asks;
            await asks.RequestFromConciergeAsync("Alpha", null, @"Z:\sessions", "read", "the nightly script reads them", Ct);
            requestId = $"folder:{Assert.Single(asks.Asks()).Id}";
            engine.HasOpenCard = _ => true;
            await engine.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
            await Quiet(engine);
            await Check(engine, clock, 0);
            var entry = Assert.Single(engine.BlockedOnPersonNow());
            Assert.Equal([requestId], entry.RequestIds);
        }
    }
}


