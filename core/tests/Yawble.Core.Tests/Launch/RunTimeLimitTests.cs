using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A run's time limit counts work time: the time since its start minus the time it waited in the heavy-work lease's queue,
/// up to a bound from the start. The real supervisor and the real lease run on a fake clock the test moves; only fakes
/// stand behind them, and no test sleeps for a limit (the short real waits only let the supervisor's 1 ms poll see the
/// clock).
/// </summary>
public sealed class RunTimeLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
    private static readonly MemberRef Ada = new(1, 1, "Alpha", "Ada", MemberRole.Member);
    private static readonly MemberRef Bo = new(2, 1, "Alpha", "Bo", MemberRole.Member);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private sealed class Rig : IDisposable
    {
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public HashSet<long> Active { get; } = [];
        public HeavyLease Lease { get; }
        public RunActivity Activity { get; }
        public FakeProcess Process { get; } = new(RunKind.Headless);
        public RunSupervisor Supervisor { get; }
        public RunTime Time { get; }
        public RunContext Hog { get; }
        public RunContext Me { get; }
        public Task<SupervisedExit> Exit { get; }
        private readonly CancellationTokenSource _shutdown = new();
        private readonly bool _withTime;

        /// <param name="limitSec">The run's limit; the supervisor gets the run's time unless <paramref name="withTime"/> is false.</param>
        public Rig(int limitSec, bool withTime = true)
        {
            _withTime = withTime;
            Lease = new HeavyLease(Clock, () => 1, Active.Contains, (key, member) => new RunContext(null!, key, member, []), () => true);
            Hog = Run(1, Ada);
            Me = Run(2, Bo);
            Activity = new RunActivity(Clock);
            Time = new RunTime(S(limitSec), Clock);
            if (withTime) Me.RunTime = Time;
            Me.IdleClock = Activity;
            Supervisor = new RunSupervisor(Process, limitSec, 0, Activity, null, Clock,
                new SupervisorOptions { Poll = TimeSpan.FromMilliseconds(1), KillBound = TimeSpan.FromSeconds(2), Drain = TimeSpan.FromMilliseconds(10) },
                runTime: withTime ? Time : null);
            Exit = Supervisor.RunAsync(_shutdown.Token);
        }

        private RunContext Run(long id, MemberRef member)
        {
            Active.Add(id);
            return new RunContext(null!, id, member, [new Message(10, MessageTypes.Instruction(member), "{}", MessageTypes.PersonSource, 10, null, 0, Start)]);
        }

        /// <summary>The supervisor has started its clock (it does so on its own thread).</summary>
        public async Task StartedAsync()
        {
            // A rig without the run's time has no start to read: the supervisor's first polls are all there is to wait for.
            if (_withTime) while (Time.Started is null) await Task.Delay(1, Ct);
            await Task.Delay(50, Ct);
        }

        public void Advance(double seconds) => Clock.Advance(S(seconds));

        /// <summary>The supervisor polls (1 ms) on the new time; whether it ended the run is then settled.</summary>
        public async Task<bool> StillRunningAsync()
        {
            await Task.Delay(80, Ct);
            return !Exit.IsCompleted;
        }

        public async Task<SupervisedExit> EndedAsync() => await Exit.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        public void Shutdown() => _shutdown.Cancel();

        public void Dispose() => _shutdown.Dispose();
    }

    // ------------------------------------------------------------------ the rules

    [Fact]
    public async Task ARunQueuedLongerThanItsLimit_ThenWorks_EndsAtTheLimitOfWorkTime()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Advance(10); // 10 s of work
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        Assert.StartsWith("queued", rig.Lease.Lease(rig.Me, "acquire", "tests"));
        rig.Advance(700); // longer than the limit, all of it queued
        Assert.True(await rig.StillRunningAsync());
        Assert.Equal(S(700), rig.Time.Read().Queued);

        rig.Lease.Lease(rig.Hog, "release", null); // the lease is given to the run: the clock counts again
        Assert.Equal(S(590), rig.Time.Read().WorkLeft);
        rig.Advance(589);
        Assert.True(await rig.StillRunningAsync());
        rig.Advance(1);

        var exit = await rig.EndedAsync();
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.Equal(S(700), rig.Time.Read().Queued);
    }

    [Fact]
    public async Task SeveralWaitsInOneRun_AreAllLeftOut()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Advance(100);
        for (var i = 0; i < 2; i++)
        {
            rig.Lease.Lease(rig.Hog, "acquire", "build");
            rig.Lease.Lease(rig.Me, "acquire", "tests");
            rig.Advance(300);
            rig.Lease.Lease(rig.Hog, "release", null); // handed to the run
            rig.Lease.Lease(rig.Me, "release", null); // it used the lease and gave it back
            rig.Advance(100);
        }
        Assert.Equal(S(600), rig.Time.Read().Queued);
        Assert.Equal(S(300), rig.Time.Read().WorkLeft); // 900 s from the start, 600 of them queued
        rig.Advance(299);
        Assert.True(await rig.StillRunningAsync());
        rig.Advance(1);
        Assert.Equal(RunEnd.Timeout, (await rig.EndedAsync()).End);
    }

    [Fact]
    public async Task AWaitStillGoingWhenTheOldLimitIsReached_LetsTheRunGoOn()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(600); // the old limit: from the start it would end here
        Assert.True(await rig.StillRunningAsync());
        rig.Advance(1);
        Assert.True(await rig.StillRunningAsync());
        Assert.Equal(S(601), rig.Time.Read().Queued);
        Assert.Equal(S(600), rig.Time.Read().WorkLeft);
    }

    [Fact]
    public async Task TheUpperBoundEndsARunThatIsStillQueued()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        Assert.Equal(S(2400), rig.Time.Bound);
        rig.Advance(10);
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(2389); // 2399 s from the start
        Assert.True(await rig.StillRunningAsync());
        Assert.Equal(S(1), rig.Time.Read().BoundLeft);
        rig.Advance(1);

        var exit = await rig.EndedAsync();
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.True(rig.Time.Read().WorkLeft > TimeSpan.Zero); // the bound ended it, not the limit
    }

    [Fact]
    public async Task ARunWithNoWaits_EndsAtTheSameMomentAsOneWithoutRunTime()
    {
        foreach (var withTime in new[] { true, false })
        {
            using var rig = new Rig(600, withTime);
            await rig.StartedAsync();
            rig.Advance(599);
            Assert.True(await rig.StillRunningAsync());
            rig.Advance(1);
            var exit = await rig.EndedAsync();
            Assert.Equal(RunEnd.Timeout, exit.End);
            Assert.Equal(1, rig.Process.TimeoutKillCalls);
        }
    }

    [Fact]
    public async Task AScriptWait_TheIdleClockHeld_StillCountsTowardTheLimit()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Activity.Hold(); // as ScriptTools does while the agent waits for a script
        rig.Advance(400);
        rig.Activity.Resume();
        Assert.Equal(TimeSpan.Zero, rig.Time.Read().Queued);
        rig.Advance(199);
        Assert.True(await rig.StillRunningAsync());
        rig.Advance(1);
        Assert.Equal(RunEnd.Timeout, (await rig.EndedAsync()).End);
    }

    [Fact]
    public async Task StopAndTheShutdown_EndAQueuedRunAtOnce()
    {
        using (var rig = new Rig(600))
        {
            await rig.StartedAsync();
            rig.Lease.Lease(rig.Hog, "acquire", "build");
            rig.Lease.Lease(rig.Me, "acquire", "tests");
            rig.Advance(30);
            Assert.True(await rig.StillRunningAsync());
            rig.Supervisor.RequestStop();
            Assert.Equal(RunEnd.Stopped, (await rig.EndedAsync()).End);
        }
        using (var rig = new Rig(600))
        {
            await rig.StartedAsync();
            rig.Lease.Lease(rig.Hog, "acquire", "build");
            rig.Lease.Lease(rig.Me, "acquire", "tests");
            rig.Shutdown();
            Assert.Equal(RunEnd.Interrupted, (await rig.EndedAsync()).End);
        }
    }

    [Fact]
    public async Task ARunThatEndsWhileQueued_LeavesTheQueueAndItsWaitStops()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(60);
        rig.Active.Remove(2); // the run ended
        rig.Lease.ReleaseLeaseOf(2);
        rig.Advance(500);
        Assert.Empty(rig.Lease.Queue);
        Assert.Equal(S(60), rig.Time.Read().Queued);
    }

    [Fact]
    public void AQueuedWaitIsOnlyCountedOnce_AndALeaveWithoutAJoinChangesNothing()
    {
        var clock = new SteppedTimeProvider(Start);
        void At(double seconds) => clock.Advance(Start.AddSeconds(seconds) - clock.Now);
        var time = new RunTime(S(600), clock);
        time.Begin();
        At(5);
        time.QueueLeft();
        At(10);
        time.QueueJoined();
        At(20);
        time.QueueJoined(); // asking again keeps the first moment
        At(30);
        Assert.Equal(S(20), time.Read().Queued);
        At(40);
        time.QueueLeft();
        At(50);
        time.QueueLeft();
        At(100);
        Assert.Equal(new RunTimeReading(S(30), S(530), S(2300)), time.Read());
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public void TheElapsedTime_IsNullBeforeTheStart_ThenCountsWaitsToo_AndAClockChangeDoesNotTouchIt(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        var time = new RunTime(S(600), clock);
        clock.Advance(S(50)); // made before the run starts: that time is not the run's
        Assert.Null(time.Elapsed);
        Assert.Null(time.Started);
        Assert.Equal(new RunTimeReading(TimeSpan.Zero, S(600), S(2400)), time.Read());

        time.Begin();
        Assert.Equal(TimeSpan.Zero, time.Elapsed);
        clock.Advance(S(10));
        time.QueueJoined();
        clock.JumpWall(TimeSpan.FromHours(hours));
        clock.Advance(S(20));
        time.QueueLeft();
        time.Begin(); // a second start changes nothing
        Assert.Equal(S(30), time.Elapsed);
        Assert.Equal(new RunTimeReading(S(20), S(590), S(2370)), time.Read());
        Assert.Equal(Start.AddSeconds(50), time.Started); // the clock time it began at, as the clock was then
    }

    // ------------------------------------------------------------------ the reason a run ended

    private static string Reason(SupervisedExit exit, int limitSec) =>
        SandboxLauncher.ReasonFor(exit.End, exit, new ComputeLimits(1800, limitSec))!;

    [Fact]
    public async Task TheLimitReachedWithNoWait_KeepsTodaysText()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Advance(600);
        var exit = await rig.EndedAsync();
        Assert.False(exit.TimeHit!.UpperBound);
        Assert.Equal(TimeSpan.Zero, exit.TimeHit.Queued);
        Assert.Equal("timeout: ended at the 600 s wall-clock limit", Reason(exit, 600));
    }

    [Fact]
    public async Task TheLimitReachedAfterWaits_SaysHowLongTheRunWaited()
    {
        using var rig = new Rig(7200);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(6300); // 1 h 45 min queued
        rig.Lease.Lease(rig.Hog, "release", null);
        rig.Advance(7199);
        Assert.True(await rig.StillRunningAsync());
        rig.Advance(1);
        var exit = await rig.EndedAsync();
        Assert.Equal("timeout: ended at the 7200 s wall-clock limit; it also waited 1 h 45 min for the heavy-work lease", Reason(exit, 7200));
    }

    [Fact]
    public async Task TheUpperBoundReached_SaysItWasTheBoundItsLengthAndTheWait_AndTheQueueLeftLaterChangesNothing()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(2400);
        var exit = await rig.EndedAsync();
        // The run's end clears its place in the queue and the clock moves on: the exit already carries what was decided.
        rig.Active.Remove(2);
        rig.Lease.ReleaseLeaseOf(2);
        rig.Advance(5000);
        Assert.Equal(S(2400), rig.Time.Read().Queued);
        Assert.True(exit.TimeHit!.UpperBound);
        Assert.Equal(S(2400), exit.TimeHit.Queued);
        var reason = Reason(exit, 600);
        Assert.Equal("timeout: ended at the upper bound of 40 min from its start, before its 600 s limit of work time was used; it waited 40 min for the heavy-work lease", reason);
        Assert.StartsWith("timeout", reason);
    }

    [Fact]
    public async Task BothLimitsReachedAtTheSamePoll_NameTheWorkTimeLimit()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(1800); // 30 min queued
        rig.Lease.Lease(rig.Hog, "release", null);
        rig.Advance(599);
        Assert.True(await rig.StillRunningAsync());
        rig.Advance(1); // work 600 s and 2400 s from the start in one step
        var exit = await rig.EndedAsync();
        Assert.False(exit.TimeHit!.UpperBound);
        Assert.Equal("timeout: ended at the 600 s wall-clock limit; it also waited 30 min for the heavy-work lease", Reason(exit, 600));
    }

    [Fact]
    public async Task TheSandboxEndingTheRunAtItsOwnTimeout_IsTheUpperBound_WhenTheRunWaited()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(2399); // the sandbox's timeout (the bound) fires a moment before the supervisor sees it
        rig.Process.ExitWith(new SandboxExit(-1, true));
        var exit = await rig.EndedAsync();
        Assert.True(exit.SandboxTimedOut);
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.True(exit.TimeHit!.UpperBound);
        Assert.Equal("timeout: ended at the upper bound of 40 min from its start, before its 600 s limit of work time was used; it waited 40 min for the heavy-work lease", Reason(exit, 600));
    }

    [Fact]
    public async Task TheSandboxEndingARunThatNeverWaited_GivesTheLimitText()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Advance(599);
        rig.Process.ExitWith(new SandboxExit(-1, true));
        var exit = await rig.EndedAsync();
        Assert.False(exit.TimeHit!.UpperBound);
        Assert.Equal("timeout: ended at the 600 s wall-clock limit", Reason(exit, 600));
    }

    [Fact]
    public async Task ARunWithoutRunTime_KeepsTodaysTextsForEveryTimeout()
    {
        using var rig = new Rig(600, withTime: false);
        await rig.StartedAsync();
        rig.Advance(600);
        var exit = await rig.EndedAsync();
        Assert.Null(exit.TimeHit);
        Assert.Equal("timeout: ended at the 600 s wall-clock limit", Reason(exit, 600));
    }

    [Theory]
    [InlineData(0, "0 s")]
    [InlineData(45, "45 s")]
    [InlineData(60, "1 min")]
    [InlineData(2700, "45 min")]
    [InlineData(14400, "4 h")]
    [InlineData(6300, "1 h 45 min")]
    [InlineData(86400, "24 h")]
    public void ALengthReadsInHoursAndMinutes(int seconds, string text) => Assert.Equal(text, RunTimeTexts.Length(S(seconds)));

    // ------------------------------------------------------------------ the lease answers

    [Fact]
    public async Task AQueuedRunWithLittleBoundLeft_IsWarned_AndNotToldNotToEndItsTurn()
    {
        using var rig = new Rig(600); // a bound of 40 min
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Advance(1499); // 15 min and 1 s left: not yet
        Assert.Equal("queued, position 1; Alpha/Ada holds it for \"build\" since 09:00 UTC (24 min). Call lease with action wait (repeat it until you hold the lease); do not end your turn or start a timer.",
            rig.Lease.Lease(rig.Me, "acquire", "tests"));
        rig.Advance(1); // 15 min left
        var queued = rig.Lease.Lease(rig.Me, "acquire", "tests");
        Assert.Equal("queued, position 1; Alpha/Ada holds it for \"build\" since 09:00 UTC (25 min). Only 15 min are left before this run reaches its upper bound, and waiting uses them up. " +
            "Hand back what you have now, naming the step not run, unless the step fits in the time left. If it fits, call lease with action wait.", queued);
        Assert.DoesNotContain("do not end your turn", queued);
    }

    [Fact]
    public async Task AGrantedRunWithLittleWorkTimeLeft_IsWarned_AndSoIsTheNoticeItIsGiven()
    {
        using var rig = new Rig(600);
        await rig.StartedAsync();
        rig.Lease.Lease(rig.Hog, "acquire", "build");
        rig.Lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(1500);
        rig.Lease.Lease(rig.Hog, "release", null); // handed to the run: 10 min of work time, 15 min to the bound
        Assert.Equal("You now hold the heavy-work lease for \"tests\"; run it, then release. Only 10 min of work time are left; the run ends then. " +
            "Hand back what you have now, naming the step not run, unless the step fits in the time left.", rig.Lease.TakeLeaseNotice(2));
        var granted = rig.Lease.Lease(rig.Me, "status", null);
        Assert.EndsWith("Run it, then call lease with action release as soon as it finishes. Only 10 min of work time are left; the run ends then. " +
            "Hand back what you have now, naming the step not run, unless the step fits in the time left.", granted);
        Assert.DoesNotContain("do not end your turn", granted);
    }

    [Fact]
    public async Task AGrantedRunWithTimeToSpare_AndARunWithNoRunTime_GetTodaysTexts()
    {
        using var rig = new Rig(7200);
        await rig.StartedAsync();
        rig.Advance(60);
        var mine = rig.Lease.Lease(rig.Me, "acquire", "tests");
        Assert.Equal("ok: you hold the heavy-work lease for \"tests\" (since 09:01 UTC, at most 30 minutes). Run it, then call lease with action release as soon as it finishes.", mine);
        rig.Advance(1500); // the hog has no run time: its answers never carry the warning, however late
        Assert.StartsWith("queued, position 1; Alpha/Bo holds it", rig.Lease.Lease(rig.Hog, "acquire", "build"));
        Assert.EndsWith("do not end your turn or start a timer.", rig.Lease.Lease(rig.Hog, "acquire", "build"));
        Assert.DoesNotContain("Only", rig.Lease.Lease(rig.Hog, "status", null));
    }

    // ------------------------------------------------------------------ the bound, and what follows it

    [Theory]
    [InlineData(600, 2400)]
    [InlineData(7200, 28800)] // the default 2 h limit: 8 h
    [InlineData(21600, 86400)] // four times would pass the policy's own ceiling
    [InlineData(43200, 86400)]
    [InlineData(86400, 86400)] // the limit itself is never cut short
    public void TheBoundIsFourTimesTheLimit_UpToTheCeiling_NeverBelowTheLimit(int limitSec, int boundSec)
    {
        Assert.Equal(S(boundSec), RunTimeRules.Bound(limitSec));
        Assert.Equal(S(boundSec), new RunTime(S(limitSec), TimeProvider.System).Bound);
    }

    [Fact]
    public void TheSandboxRequestsTimeoutIsTheBound_AndItsInvariantsStillHold()
    {
        var wall = PolicyFixtures.Global.Compute.WallTimeoutSec;
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
        Assert.Equal((long)RunTimeRules.Bound(wall).TotalMilliseconds, compiled.Request["process"]!["timeout"]!.GetValue<long>());
        Assert.True(compiled.Request["process"]!["timeout"]!.GetValue<long>() > wall * 1000L);
        Assert.Equal(wall, compiled.Compute.WallTimeoutSec); // the limit itself is what the supervisor and the reason text use
    }

    [Fact]
    public void TheTokenOutlivesALongWait_IsExpiredAfterTheBoundPlusGrace_AndIsRevokedAtTheEnd()
    {
        var clock = new DeliverableExpiryTests.ManualClock(Start);
        var tokens = new RunTokenRegistry(clock);
        var life = RunTimeRules.Bound(7200) + TimeSpan.FromMinutes(5);
        var token = tokens.Issue(7, life);

        clock.Advance(TimeSpan.FromHours(7)); // queued most of an 8 h bound
        Assert.Equal(TokenCheck.Valid, tokens.Check(7, token.Value));
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(4));
        Assert.Equal(TokenCheck.Valid, tokens.Check(7, token.Value));
        tokens.Revoke(7);
        Assert.Equal(TokenCheck.Revoked, tokens.Check(7, token.Value));

        var late = tokens.Issue(8, life);
        clock.Advance(life);
        Assert.Equal(TokenCheck.Expired, tokens.Check(8, late.Value));
    }

    // ------------------------------------------------------------------ the doctor

    private static async Task<IReadOnlyList<StuckMember>> StuckAsync(DoctorHostTeams teams) =>
        (await teams.ListAsync(Ct)).Single(t => t.Name == "Alpha").Stuck;

    private static void RunningRow(TempDb db, long member)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES (900, 'x', '{}', 'person', 900, 0, 't');
            INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at)
            VALUES ($m, 1, 900, 900, 1, 'running', 't', $at);
            """;
        cmd.Parameters.AddWithValue("$m", member);
        cmd.Parameters.AddWithValue("$at", Start.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task TheDoctor_NeverReportsARunInsideItsBound_AndReportsOnePastItPlusSlack()
    {
        using var db = new TempDb();
        await using var engine = new BusEngine(db.OpenStore(), new ScriptedRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var ada = (await engine.AllMemberRowsAsync(Ct)).Single(m => m.Name == "Ada").Id;
        RunningRow(db, ada); // a run the core does not hold: the global limit counts
        var clock = new DeliverableExpiryTests.ManualClock(Start);

        // The default 2 h limit: the run may last 8 h, and 1 h more before it is reported (the old fixed 3 h is gone).
        var teams = new DoctorHostTeams(engine, db.ConnectionString, clock, globalWallSec: () => 7200);
        clock.Now = Start.AddHours(5);
        Assert.Empty(await StuckAsync(teams));
        clock.Now = Start.AddHours(9);
        Assert.Empty(await StuckAsync(teams));
        clock.Now = Start.AddHours(9).AddMinutes(1);
        Assert.Equal("Ada", Assert.Single(await StuckAsync(teams)).Name);

        // A 1 h global limit: 4 h, and the same slack.
        var shorter = new DoctorHostTeams(engine, db.ConnectionString, clock, globalWallSec: () => 3600);
        clock.Now = Start.AddHours(5);
        Assert.Empty(await StuckAsync(shorter));
        clock.Now = Start.AddHours(5).AddMinutes(1);
        Assert.Single(await StuckAsync(shorter));
    }

    [Fact]
    public async Task TheDoctor_CountsAMembersOwnLimitOverride_ForARunTheCoreHolds()
    {
        using var db = new TempDb();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            run.RunTime = new RunTime(TimeSpan.FromHours(4), TimeProvider.System); // the member's override of the limit: a 16 h bound
            started.TrySetResult();
            try { await release.Task.WaitAsync(ct); } catch (OperationCanceledException) { }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Ada", "work", ct: Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var ada = (await engine.AllMemberRowsAsync(Ct)).Single(m => m.Name == "Ada").Id;
        var startedAt = DateTimeOffset.Parse(RunStartedAt(db, ada), System.Globalization.CultureInfo.InvariantCulture);
        var clock = new DeliverableExpiryTests.ManualClock(startedAt);
        var teams = new DoctorHostTeams(engine, db.ConnectionString, clock, globalWallSec: () => 7200);

        clock.Now = startedAt.AddHours(16).AddMinutes(59); // past the global 9 h, inside the member's own 16 h + 1 h
        Assert.Empty(await StuckAsync(teams));
        clock.Now = startedAt.AddHours(17).AddMinutes(1);
        Assert.Equal("Ada", Assert.Single(await StuckAsync(teams)).Name);
        release.TrySetResult();
    }

    private static string RunStartedAt(TempDb db, long member)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT started_at FROM runs WHERE member_id = $m AND state = 'running' ORDER BY id DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$m", member);
        return (string)cmd.ExecuteScalar()!;
    }
}
