using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The functions the engine and the screens' reads share, called with values alone: no engine, and no database but
/// where a function reads one. Runs are records with no agent behind them.
/// </summary>
public sealed class BusFactsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly MemberRef Manager = new(1, 1, "Alpha", "Manager", MemberRole.Manager);
    private static readonly MemberRef Dev = new(2, 1, "Alpha", "Dev", MemberRole.Member);

    private static Message Msg(long seq, string type, string payload, string source, long correlation = 1, long? cause = null, DateTimeOffset? at = null) =>
        new(seq, type, payload, source, correlation, cause, 0, at ?? T0);

    private static Message Instruction(long seq, MemberRef to, string text, DateTimeOffset? at = null) =>
        Msg(seq, MessageTypes.Instruction(to), BatchText.InstructionPayload(text), MessageTypes.PersonSource, at: at);

    private static RunContext Run(long runId, MemberRef member, params Message[] items) => new(null!, runId, member, items);

    private static BusStore.PendingRow Pending(MemberRef to, long seq, string type, string source, long? cause = null, long? handbackRun = null, bool started = false) =>
        new(to.Qualified, seq, started, null, 1, type, source, cause, handbackRun, false);

    // ------------------------------------------------------------------ hand-backs and waits

    [Fact]
    public void A_hand_back_waits_for_the_run_its_payload_names_and_for_no_other()
    {
        var sender = Run(7, Dev, Instruction(1, Dev, "do it"));
        var other = Run(8, Dev, Instruction(1, Dev, "do it"));
        var row = Pending(Manager, 5, MessageTypes.Handback, Dev.Qualified, cause: 1, handbackRun: 7);

        Assert.Same(sender, BusFacts.HeldBy(row, [other, sender]));
        Assert.Null(BusFacts.HeldBy(row, [other]));
        Assert.Null(BusFacts.HeldBy(row with { Type = MessageTypes.Progress }, [sender]));
    }

    [Fact]
    public void A_hand_back_that_names_no_run_waits_for_the_senders_run_of_the_same_cause()
    {
        var sender = Run(7, Dev, Instruction(1, Dev, "do it"));
        var row = Pending(Manager, 5, MessageTypes.Handback, Dev.Qualified, cause: 1);

        Assert.Same(sender, BusFacts.HeldBy(row, [sender]));
        Assert.Null(BusFacts.HeldBy(row with { Causation = 99 }, [sender]));
    }

    [Fact]
    public void Undelivered_work_says_why_it_has_not_started()
    {
        var sender = Run(7, Dev, Instruction(1, Dev, "do it"));
        var handback = Pending(Manager, 5, MessageTypes.Handback, Dev.Qualified, cause: 1, handbackRun: 7);
        var instruction = Pending(Manager, 6, MessageTypes.Instruction(Manager), MessageTypes.PersonSource);
        BusStore.QueueRow[] queued = [new(1, Manager.Id, "2026-03-01T10:00:00Z")];
        var nobodyHeld = new HashSet<long>();

        Assert.Equal((WaitStates.Held, null), BusFacts.WaitOf(Manager.Id, 1, [instruction], queued, new HashSet<long> { 1 }, [sender]));
        Assert.Equal((WaitStates.WaitsForRun, "Dev"), BusFacts.WaitOf(Manager.Id, 1, [handback], queued, nobodyHeld, [sender]));
        Assert.Equal((WaitStates.Queued, null), BusFacts.WaitOf(Manager.Id, 1, [handback, instruction], queued, nobodyHeld, [sender]));
        Assert.Equal((WaitStates.Pending, null), BusFacts.WaitOf(Manager.Id, 1, [instruction], [], nobodyHeld, [sender]));
    }

    [Fact]
    public void What_still_works_a_deliverable_names_the_other_runs_and_counts_the_pending_deliveries()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        var team = store.CreateTeam("Alpha");
        var manager = store.AddMember(team, "Manager", MemberRole.Manager);
        var dev = store.AddMember(team, "Dev", MemberRole.Member);
        var root = store.Append(new NewMessage(MessageTypes.Instruction(manager), BatchText.InstructionPayload("Build"), MessageTypes.PersonSource));
        var told = store.Append(new NewMessage(MessageTypes.Instruction(dev), BatchText.InstructionPayload("Code"), manager.Qualified, root.Seq));
        store.AddPending(dev.Qualified, told.Seq);
        var devRun = new RunContext(null!, 7, dev, [told]);
        var ownRun = new RunContext(null!, 8, manager, [root]);

        var busy = BusFacts.Busy(manager, root.CorrelationId, watcher: null, store.TeamMembers(team), store.Pending(), store, [devRun, ownRun]);

        Assert.Equal(["Dev is running", "Dev has 1 pending delivery in this deliverable"], busy);
        Assert.Equal(manager, BusFacts.OwnerOf(store, root.CorrelationId));
        Assert.Equal(team, BusFacts.TeamId(store, "alpha"));
        Assert.Equal("no_such_team", Assert.Throws<BusRefusal>(() => BusFacts.TeamId(store, "Beta")).Code);
    }

    // ------------------------------------------------------------------ idleness and expiry

    [Fact]
    public void An_idle_deliverable_expires_its_days_after_its_last_activity()
    {
        Message[] thread = [Instruction(1, Manager, "Build", T0), Msg(2, MessageTypes.Completed, "{}", Manager.Qualified, cause: 1, at: T0.AddHours(2))];

        var idle = DeliverableIdleness.IdleOf(1, thread, [], T0.AddDays(1), [], () => 0, () => null, () => 3);

        Assert.NotNull(idle);
        Assert.Equal((T0.AddHours(2), T0.AddHours(2).AddDays(3), 3), (idle.IdleSince, idle.ExpiresAt, idle.Days));
        Assert.Null(idle.Question);
        Assert.Null(idle.WarnAt);
    }

    [Fact]
    public void A_deliverable_with_a_run_a_pending_delivery_or_a_wake_is_not_idle()
    {
        Message[] thread = [Instruction(1, Manager, "Build")];
        var now = T0.AddDays(10);

        Assert.Null(DeliverableIdleness.IdleOf(1, thread, [], now, [Run(7, Manager, thread)], () => 0, () => null, () => 3));
        Assert.Null(DeliverableIdleness.IdleOf(1, thread, [Pending(Manager, 1, thread[0].Type, MessageTypes.PersonSource)], now, [], () => 0, () => null, () => 3));
        Assert.Null(DeliverableIdleness.IdleOf(1, thread, [], now, [], () => 1, () => null, () => 3));
        Assert.Null(DeliverableIdleness.IdleOf(1, [], [], now, [], () => 0, () => null, () => 3));
        Assert.NotNull(DeliverableIdleness.IdleOf(1, thread, [], now, [], () => 0, () => null, () => 3));
    }

    [Fact]
    public void A_deliverable_that_waits_on_an_answer_is_warned_a_day_before_and_never_expires_without_a_days_notice()
    {
        Message[] thread = [Instruction(1, Manager, "Build", T0), Msg(2, MessageTypes.NeedsDecision, "{\"question\":\"Which?\"}", Manager.Qualified, cause: 1, at: T0)];

        var early = DeliverableIdleness.IdleOf(1, thread, [], T0.AddDays(1), [], () => 0, () => null, () => 3);
        var late = DeliverableIdleness.IdleOf(1, thread, [], T0.AddDays(10), [], () => 0, () => null, () => 3);
        var warned = DeliverableIdleness.IdleOf(1, thread, [], T0.AddDays(10), [], () => 0,
            () => new DeliverableExpiryRow(1, null, T0, T0.AddDays(9), 2), () => 3);

        Assert.NotNull(early);
        Assert.Equal((2L, T0.AddDays(2), false, T0.AddDays(3)), (early.Question!.Seq, early.WarnAt, early.Warned, early.ExpiresAt));
        Assert.NotNull(late); // the app was not running at warning time: a day from now
        Assert.Equal((false, T0.AddDays(11)), (late.Warned, late.ExpiresAt));
        Assert.NotNull(warned);
        Assert.Equal((true, T0.AddDays(10)), (warned.Warned, warned.ExpiresAt));
        Assert.Equal("#1 will expire tomorrow; it waits on your answer to question 2", DeliverableIdleness.WarningText(1, 2));
    }

    [Fact]
    public void A_question_the_person_answered_is_not_open_but_one_only_told_something_else_after_is()
    {
        var question = Msg(2, MessageTypes.NeedsDecision, "{\"question\":\"Which?\"}", Manager.Qualified, cause: 1);
        var answer = Msg(3, MessageTypes.Instruction(Manager), BatchText.InstructionPayload("The first"), MessageTypes.PersonSource, cause: 2);
        var later = Msg(4, MessageTypes.Instruction(Manager), BatchText.InstructionPayload("Go on"), MessageTypes.PersonSource, cause: 1);

        Assert.Same(question, DeliverableIdleness.OpenQuestion([Instruction(1, Manager, "Build"), question]));
        Assert.Null(DeliverableIdleness.OpenQuestion([Instruction(1, Manager, "Build"), question, answer]));
        // A nudge or a result told in the person's name answers nothing.
        Assert.Same(question, DeliverableIdleness.OpenQuestion([Instruction(1, Manager, "Build"), question, later]));
    }

    // ------------------------------------------------------------------ the lease as it is read

    [Fact]
    public void A_members_place_in_the_lease_is_read_from_the_holders_and_the_queue()
    {
        LeaseHold Hold(long runId, MemberRef member, string what) => new(Run(runId, member), what, T0, 0, new LeaseUse(runId, 1, member.Name, what, T0));
        LeaseHold[] holders = [Hold(7, Dev, "build")];
        LeaseHold[] queue = [Hold(8, Manager, "tests")];

        Assert.Equal(("holding", "build", (int?)null), LeaseReads.LeaseOf(Dev.Id, holders, queue));
        Assert.Equal(("waiting", "tests", (int?)1), LeaseReads.LeaseOf(Manager.Id, holders, queue));
        Assert.Null(LeaseReads.LeaseOf(99, holders, queue));
    }

    [Fact]
    public void A_runs_lease_waits_are_spans_to_their_end_or_to_now_and_join_its_holds()
    {
        var spans = LeaseReads.LeaseWaitSpans([new LeaseWait(T0, T0.AddMinutes(5)), new LeaseWait(T0.AddMinutes(3), null), new LeaseWait(T0.AddMinutes(30), T0.AddMinutes(30))], T0.AddMinutes(10));

        Assert.Equal([new ActivitySpan(T0, T0.AddMinutes(5)), new ActivitySpan(T0.AddMinutes(3), T0.AddMinutes(10))], spans);

        var activity = LeaseReads.ActivityOf(Run(7, Dev, Instruction(1, Dev, "do it")), spans, T0.AddMinutes(10));

        Assert.Empty(activity.Stalls);
        Assert.Equal([new ActivitySpan(T0, T0.AddMinutes(10))], activity.Holds);
    }

    // ------------------------------------------------------------------ fields and filters

    [Fact]
    public void A_messages_fields_are_read_from_its_payload_and_a_bad_payload_reads_as_nothing()
    {
        var m = Msg(1, MessageTypes.DeliverableExpired, "{\"detail\":\"no activity\",\"endedAt\":\"2026-03-01T10:00:00.0000000+00:00\",\"n\":3,\"blank\":\" \"}", MessageTypes.HostSource);

        Assert.Equal("no activity", MessageFields.Text(m, "detail"));
        Assert.Null(MessageFields.Text(m, "n"));
        Assert.Null(MessageFields.Text(m, "blank"));
        Assert.Equal(T0, MessageFields.Time(m, "endedAt"));
        Assert.Null(MessageFields.Time(m, "detail"));
        Assert.Null(MessageFields.Text(m with { Payload = "not json" }, "detail"));
        Assert.Null(MessageFields.Payload(m with { Payload = "[1]" }));
        Assert.Equal("First line", MessageFields.TitleOf(Instruction(1, Manager, "\n  First line\nsecond")));
        Assert.Equal("(gone)", MessageFields.TitleOf(null));
        Assert.Equal(100, MessageFields.TitleOf(Instruction(1, Manager, new string('x', 300))).Length);
    }

    [Fact]
    public void The_state_filter_matches_its_chips_and_refuses_an_unknown_word()
    {
        Assert.True(DeliverableStatuses.StateFilterMatches(null, DeliverableStatuses.Closed));
        Assert.True(DeliverableStatuses.StateFilterMatches("open", DeliverableStatuses.NeedsYou));
        Assert.False(DeliverableStatuses.StateFilterMatches("open", DeliverableStatuses.Completed));
        Assert.True(DeliverableStatuses.StateFilterMatches("closed", DeliverableStatuses.Expired));
        Assert.True(DeliverableStatuses.StateFilterMatches(" Running ", DeliverableStatuses.Running));
        Assert.Equal("bad_params", Assert.Throws<BusRefusal>(() => DeliverableStatuses.StateFilterMatches("sideways", DeliverableStatuses.Idle)).Code);
    }
}
