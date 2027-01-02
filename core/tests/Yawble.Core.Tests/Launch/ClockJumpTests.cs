using System.Text;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The computer's clock is set 5 hours forward or back while a run goes: nothing that is measured (the time limit, the
/// idle limit, the wait after the final answer, the lease, the run's token, the disk quota, the sweep) ends early or gets
/// more time, and each still ends at its own length with its own words. The clock is the test's: only its wall time jumps.
/// </summary>
public sealed class ClockJumpTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
    private static readonly MemberRef Ada = new(1, 1, "Alpha", "Ada", MemberRole.Member);
    private static readonly MemberRef Bo = new(2, 1, "Alpha", "Bo", MemberRole.Member);

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-clockjump-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static RunTime TimeOf(int limitSec, TimeProvider clock) => new(S(limitSec), clock);

    private static HeavyLease LeaseOn(TimeProvider clock) =>
        new(clock, () => 1, _ => true, (key, member) => new RunContext(null!, key, member, []), () => true);

    /// <summary>One supervised run on a clock the test moves.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly CancellationTokenSource _shutdown = new();
        private readonly int _wallSec, _idleSec;

        public SteppedTimeProvider Clock { get; } = new(Start);
        public FakeProcess Process { get; }
        public RunActivity Activity { get; }
        public RunContext Me { get; } = new(null!, 2, Bo, []);
        public Task<SupervisedExit> Exit { get; }

        public Rig(int wallSec, int idleSec = 0, bool withTime = true, string? stdout = null)
        {
            (_wallSec, _idleSec) = (wallSec, idleSec);
            Process = new FakeProcess(RunKind.Headless) { Stdout = stdout is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(stdout)) };
            Activity = new RunActivity(Clock);
            Me.IdleClock = Activity;
            if (withTime) Me.RunTime = TimeOf(wallSec, Clock);
            var output = new RunOutputBuffer();
            var answer = new FinalAnswer(AgentCli.Claude, Clock);
            output.Data += answer.Write;
            Answered = () => answer.At is not null;
            Exit = new RunSupervisor(Process, wallSec, idleSec, Activity, output, Clock,
                new SupervisorOptions { Poll = TimeSpan.FromMilliseconds(1), AfterAnswer = S(30), Drain = TimeSpan.FromMilliseconds(10) },
                answeredAt: () => answer.At, runTime: Me.RunTime).RunAsync(_shutdown.Token);
        }

        public Func<bool> Answered { get; }

        public void Advance(double seconds) => Clock.Advance(S(seconds));

        /// <summary>The supervisor has looked at the clock as it is now, twice over, and the run goes on.</summary>
        public async Task GoesOnAsync(string when)
        {
            await Task.WhenAny(Exit, Clock.PolledAfterAsync());
            Assert.False(Exit.IsCompleted, $"the run ended {when}: {(Exit.IsCompletedSuccessfully ? Exit.Result.End : null)}");
        }

        public async Task<(SupervisedExit Exit, string? Reason)> EndedAsync()
        {
            var exit = await Exit.WaitAsync(S(10), Ct);
            return (exit, SandboxLauncher.ReasonFor(exit.End, exit, new ComputeLimits(_idleSec, _wallSec)));
        }

        public void Dispose()
        {
            _shutdown.Cancel(); // a failed test leaves no supervisor polling
            _shutdown.Dispose();
        }
    }

    // ------------------------------------------------------------------ the supervisor

    [Theory]
    [InlineData(5, true)]
    [InlineData(-5, true)]
    [InlineData(5, false)]
    [InlineData(-5, false)]
    public async Task TheTimeLimit(int hours, bool withTime)
    {
        using var rig = new Rig(7200, withTime: withTime);
        await rig.GoesOnAsync("at its start");
        rig.Advance(3600);
        rig.Clock.JumpWall(TimeSpan.FromHours(hours));
        await rig.GoesOnAsync("at the jump");
        rig.Advance(3599);
        await rig.GoesOnAsync("before its limit");
        rig.Advance(1);
        var (exit, reason) = await rig.EndedAsync();
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.Equal("timeout: ended at the 7200 s wall-clock limit", reason);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task TheTimeQueuedForTheLease(int hours)
    {
        using var rig = new Rig(7200);
        await rig.GoesOnAsync("at its start");
        var lease = LeaseOn(rig.Clock);
        var hog = new RunContext(null!, 1, Ada, []);
        rig.Advance(600); // 10 min of work
        lease.Lease(hog, "acquire", "build");
        Assert.StartsWith("queued, position 1", lease.Lease(rig.Me, "acquire", "tests"));
        rig.Advance(600);
        rig.Clock.JumpWall(TimeSpan.FromHours(hours));
        await rig.GoesOnAsync("at the jump");
        rig.Advance(600);
        Assert.StartsWith("queued, position 1", lease.Lease(rig.Me, "acquire", "tests")); // the holder has had it for 20 min
        lease.Lease(hog, "release", null);

        rig.Advance(6599); // the rest of its 2 h of work, less a second
        await rig.GoesOnAsync("before its limit");
        rig.Advance(1);
        var (exit, reason) = await rig.EndedAsync();
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.Equal("timeout: ended at the 7200 s wall-clock limit; it also waited 20 min for the heavy-work lease", reason);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task TheUpperBoundOfAQueuedRun_AndTheWarningBeforeIt(int hours)
    {
        using var rig = new Rig(600); // a bound of 40 min
        await rig.GoesOnAsync("at its start");
        var lease = LeaseOn(rig.Clock);
        lease.Lease(new RunContext(null!, 1, Ada, []), "acquire", "build");
        lease.Lease(rig.Me, "acquire", "tests");
        rig.Advance(1000);
        rig.Clock.JumpWall(TimeSpan.FromHours(hours));
        await rig.GoesOnAsync("at the jump");
        rig.Advance(500);
        var queued = lease.Lease(rig.Me, "acquire", "tests");
        Assert.Contains("since 09:00 UTC (25 min)", queued); // the clock time it was taken at, and how long ago that is
        Assert.Contains("Only 15 min are left before this run reaches its upper bound", queued);
        rig.Advance(899);
        await rig.GoesOnAsync("before its bound");
        rig.Advance(1);
        var (exit, reason) = await rig.EndedAsync();
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.Equal("timeout: ended at the upper bound of 40 min from its start, before its 600 s limit of work time was used; it waited 40 min for the heavy-work lease", reason);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task TheIdleLimit(int hours)
    {
        using var rig = new Rig(86400, idleSec: 1800);
        await rig.GoesOnAsync("at its start");
        rig.Advance(100);
        rig.Activity.Touch();
        rig.Advance(900);
        rig.Clock.JumpWall(TimeSpan.FromHours(hours));
        await rig.GoesOnAsync("at the jump");
        rig.Advance(899);
        await rig.GoesOnAsync("before its idle limit");
        rig.Advance(1);
        var (exit, reason) = await rig.EndedAsync();
        Assert.Equal(RunEnd.Idle, exit.End);
        Assert.Equal("idle: no progress for 1800 s; last seen: a team tool call at 2026-12-26 09:01 UTC", reason);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task TheWaitAfterTheFinalAnswer(int hours)
    {
        using var rig = new Rig(86400, stdout: "{\"type\":\"result\",\"result\":\"done\"}\n");
        await Wait.UntilAsync(rig.Answered, "the answer seen");
        rig.Advance(10);
        rig.Clock.JumpWall(TimeSpan.FromHours(hours));
        await rig.GoesOnAsync("at the jump");
        rig.Advance(19);
        await rig.GoesOnAsync("before the 30 s were over");
        rig.Advance(1);
        var (exit, _) = await rig.EndedAsync();
        Assert.Equal(RunEnd.Completed, exit.End);
        Assert.True(exit.EndedAfterAnswer);
    }

    // ------------------------------------------------------------------ the lease, the token, the quota, the sweep

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public void TheThirtyMinuteLease(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        var lease = LeaseOn(clock);
        lease.Lease(new RunContext(null!, 1, Ada, []), "acquire", "build");
        lease.Lease(new RunContext(null!, 2, Bo, []), "acquire", "tests");
        clock.Advance(TimeSpan.FromMinutes(20));
        clock.JumpWall(TimeSpan.FromHours(hours));
        lease.TidyLease(clock.GetUtcNow());
        Assert.Equal(1, Assert.Single(lease.Holders).Run.RunId);
        clock.Advance(TimeSpan.FromMinutes(10));
        lease.TidyLease(clock.GetUtcNow());
        Assert.Equal(1, Assert.Single(lease.Holders).Run.RunId); // at the limit it still holds

        clock.Advance(S(1));
        lease.TidyLease(clock.GetUtcNow());
        var holder = Assert.Single(lease.Holders);
        Assert.Equal(2, holder.Run.RunId);
        Assert.Equal(clock.Now, holder.Since); // what people read is the clock's time
        Assert.Contains("passed its 30-minute limit and went to the next in line", lease.TakeLeaseNotice(1));

        // The one it was handed to has its own full 30 minutes.
        clock.Advance(HeavyLease.LeaseLimit);
        lease.TidyLease(clock.GetUtcNow());
        Assert.Equal(2, Assert.Single(lease.Holders).Run.RunId);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public void TheRunsToken(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        var tokens = new RunTokenRegistry(clock);
        var token = tokens.Issue(7, TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromMinutes(30));
        clock.JumpWall(TimeSpan.FromHours(hours));
        Assert.Equal(TokenCheck.Valid, tokens.Check(7, token.Value));
        clock.Advance(TimeSpan.FromMinutes(30) - S(1));
        Assert.Equal(TokenCheck.Valid, tokens.Check(7, token.Value));
        clock.Advance(S(1));
        Assert.Equal(TokenCheck.Expired, tokens.Check(7, token.Value));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task TheDiskQuotasMeasures(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        var measurer = new FakeMeasurer(1);
        var quota = new DiskQuota(["/m"], 2, measurer, clock, S(30));
        Assert.Null(quota.Check());
        await Wait.UntilAsync(() => { quota.Check(); return quota.LastBytes is not null; }, "the first measure, read");
        clock.Advance(S(10));
        clock.JumpWall(TimeSpan.FromHours(hours));
        quota.Check();
        clock.Advance(S(19));
        quota.Check();
        await Task.Delay(100, Ct); // a measure started too early would be counted by now
        Assert.Equal(1, measurer.Calls);
        clock.Advance(S(1));
        quota.Check();
        await Wait.UntilAsync(() => measurer.Calls == 2, "the second measure, 30 s after the first", S(5));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public void TheSweepOfLeftoverProcesses(int hours)
    {
        var clock = new SteppedTimeProvider(Start);
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = new RunProcessKeeper(registry, Path.Combine(_dir, RunProcessKeeper.FileName), os, clock);
        var process = new FakeProcess(RunKind.Headless);
        os.Spawn(process.Id, 1, FakeRunOs.T0, "node");
        var run = new LiveRun("r-over", 12, "alpha", "dev1", RunKind.Headless, process,
            new RunSupervisor(process, 60, 0, new RunActivity(clock), null, clock), new RunOutputBuffer());
        registry.Add(run);
        os.Refuse.Add(process.Id); // the run's end could not end it: it is left for the sweep
        registry.Remove(run);
        os.Refuse.Clear();

        clock.Advance(TimeSpan.FromMinutes(5));
        clock.JumpWall(TimeSpan.FromHours(hours));
        keeper.Tick();
        clock.Advance(TimeSpan.FromMinutes(5) - S(1));
        keeper.Tick();
        Assert.True(os.Alive(process.Id), "no sweep before 10 minutes");
        clock.Advance(S(1));
        keeper.Tick();
        Assert.False(os.Alive(process.Id), "swept after 10 minutes");
    }
}
