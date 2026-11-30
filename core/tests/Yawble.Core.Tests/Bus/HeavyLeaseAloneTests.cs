using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The heavy-work lease without an engine: the test says which runs are active, moves the clock, and calls the lease
/// as the gate's holder would. Fakes only: runs are records with no agent behind them.
/// </summary>
public sealed class HeavyLeaseAloneTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly MemberRef Ada = new(1, 1, "Alpha", "Ada", MemberRole.Member);
    private static readonly MemberRef Bo = new(2, 1, "Alpha", "Bo", MemberRole.Member);
    private static readonly MemberRef Script = new(3, 1, "Alpha", "Nightly", MemberRole.Member);

    private sealed class Rig
    {
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public HashSet<long> Active { get; } = [];
        public int AtOnce { get; set; } = 1;
        public int Changes { get; private set; }
        public HeavyLease Lease { get; }

        public Rig()
        {
            Lease = new HeavyLease(Clock, () => AtOnce, Active.Contains, (key, member) => new RunContext(null!, key, member, []), () => true)
            {
                LeaseChanged = () => Changes++,
            };
        }

        public RunContext Run(long runId, MemberRef member, long deliverable = 10)
        {
            Active.Add(runId);
            return new RunContext(null!, runId, member, [new Message(deliverable, MessageTypes.Instruction(member), "{}", MessageTypes.PersonSource, deliverable, null, 0, Start)]);
        }
    }

    [Fact]
    public void A_free_lease_is_given_at_once_and_the_next_run_queues_until_it_is_released()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada);
        var bo = rig.Run(2, Bo);

        Assert.StartsWith("ok: you hold the heavy-work lease for \"the full build\"", rig.Lease.Lease(ada, "acquire", " the  full\nbuild "));
        Assert.StartsWith("queued, position 1; Alpha/Ada holds it for \"the full build\"", rig.Lease.Lease(bo, "acquire", "tests"));
        Assert.StartsWith("queued, position 1;", rig.Lease.Lease(bo, "acquire", "tests again")); // asking again keeps its place
        Assert.Equal(("waiting", "tests", (int?)1), rig.Lease.LeaseOf(Bo.Id));
        Assert.Null(rig.Lease.TakeLeaseNotice(2));

        Assert.Equal("ok: released.", rig.Lease.Lease(ada, "release", null));

        Assert.Equal(("holding", "tests", (int?)null), rig.Lease.LeaseOf(Bo.Id));
        Assert.Equal("You now hold the heavy-work lease for \"tests\"; run it, then release.", rig.Lease.TakeLeaseNotice(2));
        Assert.Null(rig.Lease.TakeLeaseNotice(2)); // said once
        Assert.Equal(4, rig.Changes); // given, queued, handed on, released
    }

    [Fact]
    public void A_queued_run_that_releases_leaves_the_queue_and_an_unknown_action_is_refused()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada);
        var bo = rig.Run(2, Bo);
        rig.Lease.Lease(ada, "acquire", "build");
        rig.Lease.Lease(bo, "acquire", "tests");

        Assert.Equal("ok: you left the queue.", rig.Lease.Lease(bo, "release", null));

        Assert.Empty(rig.Lease.Queue);
        Assert.Equal("bad_params", Assert.Throws<BusRefusal>(() => rig.Lease.Lease(ada, "borrow", null)).Code);
        Assert.Contains("nobody waiting", rig.Lease.Lease(bo, "status", null));
    }

    [Fact]
    public void A_holder_past_the_limit_loses_the_lease_to_the_next_in_line_and_is_told()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada);
        var bo = rig.Run(2, Bo);
        rig.Lease.Lease(ada, "acquire", "build");
        rig.Lease.Lease(bo, "acquire", "tests");

        rig.Clock.Advance(HeavyLease.LeaseLimit);
        rig.Lease.TidyLease(rig.Clock.Now);
        Assert.Equal(1, Assert.Single(rig.Lease.Holders).Run.RunId); // at the limit it still holds

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Lease.TidyLease(rig.Clock.Now);

        Assert.Equal(2, Assert.Single(rig.Lease.Holders).Run.RunId);
        Assert.Contains("passed its 30-minute limit and went to the next in line", rig.Lease.TakeLeaseNotice(1));
        Assert.StartsWith("You now hold", rig.Lease.TakeLeaseNotice(2));
    }

    [Fact]
    public void A_run_that_ends_gives_up_its_lease_and_its_place()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada);
        var bo = rig.Run(2, Bo);
        var third = rig.Run(3, Script);
        rig.Lease.Lease(ada, "acquire", "build");
        rig.Lease.Lease(bo, "acquire", "tests");
        rig.Lease.Lease(third, "acquire", "image");

        rig.Active.Remove(2); // Bo's run ends while it waits
        rig.Lease.ReleaseLeaseOf(2);
        Assert.Equal(3, Assert.Single(rig.Lease.Queue).Run.RunId);

        rig.Active.Remove(1); // the holder's run ends
        rig.Lease.ReleaseLeaseOf(1);

        Assert.Equal(3, Assert.Single(rig.Lease.Holders).Run.RunId);
        Assert.Empty(rig.Lease.Queue);
    }

    [Fact]
    public void A_raised_limit_is_read_after_the_setting_changed_and_gives_the_queue_its_places()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada);
        var bo = rig.Run(2, Bo);
        rig.Lease.Lease(ada, "acquire", "build");
        rig.Lease.Lease(bo, "acquire", "tests");
        Assert.Equal(1, rig.Lease.HeavyAtOnceRead);

        rig.AtOnce = 2;
        rig.Lease.TidyLease(rig.Clock.Now);
        Assert.Single(rig.Lease.Holders); // the saved value is read again only when it is said to have changed

        rig.Lease.HeavySettingChanged();
        rig.Lease.TidyLease(rig.Clock.Now);

        Assert.Equal([1L, 2L], rig.Lease.Holders.Select(h => h.Run.RunId));
        Assert.Equal(2, rig.Lease.HeavyAtOnceRead);
        Assert.Contains("(2 of 2 at once)", rig.Lease.LeaseStatusTextNow());
    }

    [Fact]
    public async Task A_script_run_waits_its_turn_in_the_same_queue_and_a_release_ends_a_wait()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada);
        rig.Lease.Lease(ada, "acquire", "build");

        var ticket = rig.Lease.ScriptLeaseAcquire(Script, 7, "nightly image", null);
        Assert.Equal((false, (int?)1), (ticket.Held, ticket.Position));
        Assert.False(ticket.Turn.IsCompleted);
        Assert.Same(ticket.Turn, rig.Lease.ScriptLeaseAcquire(Script, 7, "nightly image", null).Turn); // it keeps its place

        rig.Lease.Lease(ada, "release", null);
        await ticket.Turn.WaitAsync(Wait.DefaultTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(-7, Assert.Single(rig.Lease.Holders).Run.RunId);
        Assert.Null(rig.Lease.TakeLeaseNotice(-7)); // a script is not told by a notice

        rig.Lease.ScriptLeaseRelease(7);
        Assert.Empty(rig.Lease.Holders);

        rig.Lease.Lease(ada, "acquire", "build");
        var waiting = rig.Lease.ScriptLeaseAcquire(Script, 8, "again", null);
        rig.Lease.ScriptLeaseRelease(8);
        Assert.True(waiting.Turn.IsCanceled);
        Assert.Empty(rig.Lease.Queue);
    }

    [Fact]
    public void A_script_run_past_the_limit_is_told_through_its_callback()
    {
        var rig = new Rig();
        string? told = null;
        var ticket = rig.Lease.ScriptLeaseAcquire(Script, 7, "nightly image", why => told = why);
        Assert.True(ticket.Held);

        rig.Clock.Advance(HeavyLease.LeaseLimit + TimeSpan.FromSeconds(1));
        rig.Lease.TidyLease(rig.Clock.Now);

        Assert.Equal("the heavy-work lease for \"nightly image\" passed its 30-minute limit and was released", told);
        Assert.Empty(rig.Lease.Holders);
    }

    [Fact]
    public void The_history_gives_a_deliverables_uses_and_a_runs_waits()
    {
        var rig = new Rig();
        var ada = rig.Run(1, Ada, deliverable: 10);
        var bo = rig.Run(2, Bo, deliverable: 11);
        rig.Lease.Lease(ada, "acquire", "build");
        rig.Lease.Lease(bo, "acquire", "tests");
        rig.Lease.ScriptLeaseAcquire(Script, 7, "nightly", null); // a script run's use is no deliverable's history
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Lease.Lease(ada, "release", null);
        rig.Clock.Advance(TimeSpan.FromMinutes(2));

        var use = Assert.Single(rig.Lease.LeaseUsesOf(11));
        Assert.Equal(("Bo", "tests", Start, (DateTimeOffset?)Start.AddMinutes(5), (DateTimeOffset?)null), (use.Member, use.What, use.AskedAt, use.GrantedAt, use.EndedAt));
        Assert.Equal(Start.AddMinutes(5), Assert.Single(rig.Lease.LeaseUsesOf(10)).EndedAt);
        Assert.Equal(2, rig.Lease.History.Count);
        Assert.Equal([new ActivitySpan(Start, Start.AddMinutes(5))], rig.Lease.ActivityOf(bo, rig.Clock.Now).Holds);
        Assert.Empty(rig.Lease.ActivityOf(ada, rig.Clock.Now).Holds); // given at once: no wait
    }

    [Fact]
    public void A_steps_name_is_one_line_of_at_most_eighty_characters()
    {
        Assert.Equal("a heavy step", HeavyLease.NormalizeWhat("  \n "));
        Assert.Equal("npm run build", HeavyLease.NormalizeWhat(" npm\trun\n build "));
        var clipped = HeavyLease.NormalizeWhat(new string('x', 200));
        Assert.Equal(HeavyLease.MaxWhatLength, clipped.Length);
        Assert.EndsWith("…", clipped);
    }
}
