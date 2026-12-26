using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Tests.Bus;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Every way a run leaves the heavy-work lease's queue gives its time back to the run exactly once: a wait cut off and
/// asked again, a release while queued, two waits back to back, and the edge limits (60 s, 24 h). Fake clock, no sleeping.
/// </summary>
public sealed class RunTimeQueueExitTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
    private static readonly MemberRef Ada = new(1, 1, "Alpha", "Ada", MemberRole.Member);
    private static readonly MemberRef Bo = new(2, 1, "Alpha", "Bo", MemberRole.Member);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private sealed class Kit
    {
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public HashSet<long> Active { get; } = [1, 2];
        public HeavyLease Lease { get; }
        public RunTime Time { get; }
        public RunContext Hog { get; }
        public RunContext Me { get; }

        public Kit(int limitSec)
        {
            Lease = new HeavyLease(Clock, () => 1, Active.Contains, (key, member) => new RunContext(null!, key, member, []), () => true);
            Hog = new RunContext(null!, 1, Ada, []);
            Me = new RunContext(null!, 2, Bo, []);
            Time = new RunTime(S(limitSec));
            Me.RunTime = Time;
            Time.Begin(Start);
            Lease.Lease(Hog, "acquire", "build");
        }

        public void Advance(double seconds) => Clock.Advance(S(seconds));

        public TimeSpan Queued => Time.Queued(Clock.Now);
    }

    [Fact]
    public void AWaitCutOffAndAskedAgain_KeepsItsPlace_AndIsCountedOnce()
    {
        var kit = new Kit(600);
        Assert.Null(kit.Lease.WaitBegin(kit.Me, "tests").Answer);
        kit.Advance(30);
        kit.Lease.WaitAnswer(kit.Me, cutOff: true);
        kit.Advance(20); // between the cut off and the next wait: still queued
        Assert.Null(kit.Lease.WaitBegin(kit.Me, "tests").Answer);
        Assert.Equal(S(50), kit.Queued);
        Assert.Single(kit.Lease.Queue);
        Assert.StartsWith("still queued", kit.Lease.WaitAnswer(kit.Me, cutOff: false));
        kit.Advance(10);

        kit.Lease.Lease(kit.Hog, "release", null); // given to the run
        kit.Advance(100);
        Assert.Equal(S(60), kit.Queued);
        Assert.Equal(S(600 - 100), kit.Time.WorkLeft(kit.Clock.Now));
    }

    [Fact]
    public void AReleaseWhileQueued_GivesTheTimeBackOnce()
    {
        var kit = new Kit(600);
        Assert.StartsWith("queued", kit.Lease.Lease(kit.Me, "acquire", "tests"));
        kit.Advance(40);
        Assert.Equal("ok: you left the queue.", kit.Lease.Lease(kit.Me, "release", null));
        kit.Advance(500);
        Assert.Equal(S(40), kit.Queued);
        Assert.Empty(kit.Lease.Queue);
        Assert.Equal(S(600 - 500), kit.Time.WorkLeft(kit.Clock.Now));
    }

    [Fact]
    public void TwoWaitsBackToBack_AddUp_WithNoGapAndNoOverlap()
    {
        var kit = new Kit(600);
        kit.Lease.Lease(kit.Me, "acquire", "one");
        kit.Advance(25);
        kit.Lease.Lease(kit.Hog, "release", null); // granted to the run at +25
        kit.Lease.Lease(kit.Me, "release", null); // used at once and returned
        kit.Lease.Lease(kit.Hog, "acquire", "build"); // another run takes it again
        kit.Lease.Lease(kit.Me, "acquire", "two");
        kit.Advance(35);
        Assert.Equal(S(60), kit.Queued); // the second wait is still going
        kit.Lease.Lease(kit.Hog, "release", null);
        kit.Advance(5);
        Assert.Equal(S(60), kit.Queued);
        Assert.Equal(S(600 - 5), kit.Time.WorkLeft(kit.Clock.Now));
    }

    [Fact]
    public void ALimitOf60Seconds_EndsAtItsLimitOfWork_AndItsBoundIsFourTimesIt()
    {
        var kit = new Kit(60);
        Assert.Equal(S(240), kit.Time.Bound);
        kit.Lease.Lease(kit.Me, "acquire", "tests");
        kit.Advance(100); // queued past the limit: the run goes on
        Assert.Null(TimeLimitHit.Decide(kit.Time, kit.Clock.Now));
        kit.Lease.Lease(kit.Hog, "release", null);
        kit.Advance(59);
        Assert.Null(TimeLimitHit.Decide(kit.Time, kit.Clock.Now));
        kit.Advance(1);
        var hit = TimeLimitHit.Decide(kit.Time, kit.Clock.Now)!;
        Assert.False(hit.UpperBound);
        Assert.Equal("timeout: ended at the 60 s wall-clock limit; it also waited 2 min for the heavy-work lease", RunTimeTexts.Timeout(60, hit));
    }

    [Fact]
    public void ALimitOf24Hours_HasNoRoomPastItself_AndAQueuedRunEndsAtTheBoundWithTheUpperBoundText()
    {
        var kit = new Kit(86400);
        Assert.Equal(S(86400), kit.Time.Bound);
        kit.Advance(3600);
        // A holder's own lease lapses long before 23 h, so the queue is entered on the run's time directly.
        kit.Time.QueueJoined(kit.Clock.Now);
        kit.Advance(86400 - 3600 - 1);
        Assert.Null(TimeLimitHit.Decide(kit.Time, kit.Clock.Now));
        kit.Advance(1);
        var hit = TimeLimitHit.Decide(kit.Time, kit.Clock.Now)!;
        Assert.True(hit.UpperBound);
        Assert.StartsWith("timeout: ended at the upper bound of 24 h from its start", RunTimeTexts.Timeout(86400, hit));
        Assert.Contains("it waited 23 h for the heavy-work lease", RunTimeTexts.Timeout(86400, hit));
    }
}
