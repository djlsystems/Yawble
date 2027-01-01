using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Ops;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The computer's clock is set 5 hours forward or back while work goes: the checks on that work (the stuck-run check, the
/// stall watcher, a run's next try, the write rate, the pace of the cloud calls) neither report, nudge, hold nor refuse it
/// for that, and still find what is really late. The clock is the test's: only its wall time is set.
/// </summary>
public sealed class ClockSetChecksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Years ahead of the computer's own clock: the engine's trigger sweep goes by that one.
    private static readonly DateTimeOffset Start = new(2031, 3, 4, 9, 0, 0, TimeSpan.Zero);

    private static TimeSpan Min(double minutes) => TimeSpan.FromMinutes(minutes);

    // ------------------------------------------------------------------ the doctor's stuck-run check

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_TheDoctorReportsARunOnlyPastItsBound(int hours)
    {
        using var db = new TempDb();
        var clock = new SteppedTimeProvider(Start);
        var started = new TaskCompletionSource();
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            var time = new RunTime(TimeSpan.FromHours(2), clock); // a bound of 8 h, and 1 h more before it is reported
            time.Begin();
            run.RunTime = time;
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Ada", "work", ct: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var teams = new DoctorHostTeams(engine, db.ConnectionString, clock, globalWallSec: () => 7200);
        async Task<IReadOnlyList<StuckMember>> Stuck() => (await teams.ListAsync(Ct)).Single(t => t.Name == "Alpha").Stuck;

        clock.Advance(TimeSpan.FromHours(5));
        clock.JumpWall(TimeSpan.FromHours(hours));
        Assert.Empty(await Stuck());
        clock.Advance(TimeSpan.FromHours(4)); // at its bound and the slack
        Assert.Empty(await Stuck());
        clock.Advance(Min(1));
        Assert.Equal(new StuckMember("Ada", TimeSpan.FromHours(9) + Min(1)), Assert.Single(await Stuck()));
    }

    // ------------------------------------------------------------------ the stall watcher

    private static async Task<BusEngine> EngineOn(TempDb db, SteppedTimeProvider clock, bool watch)
    {
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(50), IdleOffer = false, StallWatch = watch }) { ElapsedClock = clock };
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.StartAsync(Ct);
        return engine;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_AStalledDeliverableIsNudgedAfterItsGracePeriod_NotBeforeAndNotHoursLater(int hours)
    {
        using var db = new TempDb();
        var clock = new SteppedTimeProvider(Start);
        await using var engine = await EngineOn(db, clock, watch: false);
        var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

        Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct)); // first seen
        var since = clock.Now;
        clock.Advance(Min(1));
        clock.JumpWall(TimeSpan.FromHours(hours));
        Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
        clock.Advance(Min(4) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
        Assert.Equal(since, (await engine.StallOfAsync(root.Seq, Ct))!.StalledSince); // what people read stays the time it was seen at
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await engine.CheckStallsAsync(clock.Now, Ct));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_TheStallCheckGoesOnEveryMinute(int hours)
    {
        using var db = new TempDb();
        var clock = new SteppedTimeProvider(Start);
        await using var engine = await EngineOn(db, clock, watch: true);
        var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
        async Task<bool> Seen() => (await engine.StallOfAsync(root.Seq, Ct))?.StalledSince is not null;
        await Wait.UntilAsync(Seen, "the dead end seen at the run's end");
        await engine.PauseTeamAsync("Alpha", Ct);
        clock.Advance(DeliverableStallWatch.CheckInterval);
        await Wait.UntilAsync(async () => !await Seen(), "the minute's check to see the pause");

        clock.JumpWall(TimeSpan.FromHours(hours));
        await engine.ResumeTeamAsync("Alpha", Ct);
        clock.Advance(DeliverableStallWatch.CheckInterval);
        await Wait.UntilAsync(Seen, "the next minute's check to see the dead end", TimeSpan.FromSeconds(8));
    }

    // ------------------------------------------------------------------ a run that did not start

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_ARunThatDidNotStartGoesAgainAfterItsDelay(int hours)
    {
        var tries = 0;
        var runner = new ScriptedRunner().On("Alpha/Ada", (_, _) =>
            Task.FromResult(Interlocked.Increment(ref tries) == 1 ? new RunResult(false, "no clone", FailureClasses.NotStarted) : RunResult.Ok));
        using var db = new TempDb();
        var clock = new SteppedTimeProvider(Start);
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions
        {
            SafetyPoll = TimeSpan.FromMilliseconds(50), IdleOffer = false, StallWatch = false, NotStartedRetryDelay = TimeSpan.FromSeconds(20),
        }) { ElapsedClock = clock };
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        using var store = db.OpenStore();
        await Wait.UntilAsync(() => Volatile.Read(ref tries) == 1 && store.FailureClassOf(runner.Admitted[0].RunId) == FailureClasses.NotStarted, "the first try over");
        await engine.PumpPassAsync(Ct); // the gate was free: its wait is set

        clock.Advance(TimeSpan.FromSeconds(10));
        clock.JumpWall(TimeSpan.FromHours(hours));
        await engine.PumpPassAsync(Ct);
        await Task.Delay(200, Ct); // a try let go too early would have come by now
        Assert.Equal(1, Volatile.Read(ref tries));
        clock.Advance(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Volatile.Read(ref tries) == 2, "the second try", TimeSpan.FromSeconds(8));
    }

    // ------------------------------------------------------------------ the write rate and the pace of the cloud calls

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public void ClockSet_AMemberOverTheWriteRateIsTakenAgainAMinuteLater(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        var limiter = new BusWriteLimiter(clock);
        for (var i = 0; i < BusLimits.WritesPerShortWindow; i++) Assert.Null(limiter.Admit(1, 7));
        clock.Advance(TimeSpan.FromSeconds(20));
        clock.JumpWall(TimeSpan.FromHours(hours));

        var refused = limiter.Admit(1, 7)!;
        Assert.Equal((BusLimits.ShortWindow, BusLimits.ShortWindow - TimeSpan.FromSeconds(20)), (refused.Window, refused.RetryAfter));
        clock.Advance(refused.RetryAfter);
        Assert.Null(limiter.Admit(1, 7));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_ACallWaitingForTheCloudsWindowGoesWhenItEnds(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        using var pacer = new CloudPacer(clock, startingLimit: 1);
        await pacer.WaitAsync("a", Ct);
        var second = pacer.WaitAsync("a", Ct);
        clock.Advance(TimeSpan.FromSeconds(30));
        clock.JumpWall(TimeSpan.FromHours(hours));
        var third = pacer.WaitAsync("b", Ct);
        Assert.False(second.IsCompleted || third.IsCompleted);
        Assert.Equal(clock.Now + TimeSpan.FromSeconds(30), pacer.State.ResumesAt); // shown in the clock's time as it is now

        clock.Advance(TimeSpan.FromSeconds(30));
        await Task.WhenAny(second, third).WaitAsync(TimeSpan.FromSeconds(8), Ct);
        clock.Advance(CloudPacer.DefaultWindow);
        await Task.WhenAll(second, third).WaitAsync(TimeSpan.FromSeconds(8), Ct);

        // The same for a 429: the wait the cloud asked for, no longer.
        pacer.Observe(429, limit: 1, remaining: 0, resetSeconds: null, retryAfterSeconds: 40);
        var held = pacer.WaitAsync("a", Ct);
        clock.Advance(TimeSpan.FromSeconds(10));
        clock.JumpWall(TimeSpan.FromHours(hours));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(held.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await held.WaitAsync(TimeSpan.FromSeconds(8), Ct);
    }
}
