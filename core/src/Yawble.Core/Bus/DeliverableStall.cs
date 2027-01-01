using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>
/// What the stall watcher saw keep a deliverable in motion. Every true is a blocker: the deliverable is at a dead end only
/// when none is.
/// </summary>
public sealed record StallFacts
{
    /// <summary>A question (needs_decision) or a blocked report in it waits on the person's answer.</summary>
    public bool WaitsOnPerson { get; init; }

    /// <summary>A member of the team runs, or has a terminal session open.</summary>
    public bool MemberRunning { get; init; }

    /// <summary>A member of the team is queued, has work not yet delivered or started, or waits to try a run again.</summary>
    public bool RunQueued { get; init; }

    /// <summary>
    /// A member (not the Manager) set a wake_me in the deliverable that has not fired: its wake brings it back (a member's
    /// run that ends so does not wake the Manager either). Counted until the wake's due time plus the grace period, never longer.
    /// </summary>
    public bool MemberWakeSet { get; init; }

    /// <summary>An integration, network, tool or folder ask of the team waits for the person.</summary>
    public bool PendingAsk { get; init; }

    /// <summary>A host task (program) of the team waits for the person's approval.</summary>
    public bool HostTaskApproval { get; init; }

    /// <summary>A host task run of the team is queued or running.</summary>
    public bool HostRun { get; init; }

    /// <summary>A script run of the team is in progress.</summary>
    public bool ScriptRun { get; init; }

    /// <summary>A wake (wake_me) in the deliverable is due within the grace period (and not more than the grace period overdue).</summary>
    public bool WakeDue { get; init; }

    /// <summary>An automatic resume after a usage limit is still to come in the deliverable.</summary>
    public bool ResumeDue { get; init; }

    /// <summary>The team is paused or archived.</summary>
    public bool TeamPaused { get; init; }

    /// <summary>Every run slot is taken (by other teams): the team could not start a run now anyway.</summary>
    public bool NoFreeSlot { get; init; }

    /// <summary>
    /// The sentence naming the team's members whose read position is past the end of the message log; null when none is.
    /// Not a blocker (nothing is in motion): it makes the stall a raise to the person instead of a nudge.
    /// </summary>
    public string? CannotReceive { get; init; }

    /// <summary>The names of the blockers that hold, in a fixed order; empty at a dead end.</summary>
    public IReadOnlyList<string> Blockers()
    {
        var list = new List<string>();
        if (WaitsOnPerson) list.Add("waitsOnPerson");
        if (MemberRunning) list.Add("memberRunning");
        if (RunQueued) list.Add("runQueued");
        if (MemberWakeSet) list.Add("memberWakeSet");
        if (PendingAsk) list.Add("pendingAsk");
        if (HostTaskApproval) list.Add("hostTaskApproval");
        if (HostRun) list.Add("hostRun");
        if (ScriptRun) list.Add("scriptRun");
        if (WakeDue) list.Add("wakeDue");
        if (ResumeDue) list.Add("resumeDue");
        if (TeamPaused) list.Add("teamPaused");
        if (NoFreeSlot) list.Add("noFreeSlot");
        return list;
    }

    public bool DeadEnd => Blockers().Count == 0;

    /// <summary>Every condition with what was seen, for the app log.</summary>
    public string Words() =>
        $"waitsOnPerson={B(WaitsOnPerson)} memberRunning={B(MemberRunning)} runQueued={B(RunQueued)} memberWakeSet={B(MemberWakeSet)} pendingAsk={B(PendingAsk)} " +
        $"hostTaskApproval={B(HostTaskApproval)} hostRun={B(HostRun)} scriptRun={B(ScriptRun)} wakeDue={B(WakeDue)} resumeDue={B(ResumeDue)} " +
        $"teamPaused={B(TeamPaused)} noFreeSlot={B(NoFreeSlot)}" + (CannotReceive is null ? "" : "; " + CannotReceive);

    private static string B(bool b) => b ? "yes" : "no";
}

/// <summary>What the watcher does about one deliverable at one check.</summary>
public enum StallAction { None, Nudge, Raise }

/// <summary>
/// A stall as the watcher keeps it between checks: when it was first seen (shown), and when the grace period it waits now
/// started (the first sight, then each nudge).
/// </summary>
internal sealed record StallClock(DateTimeOffset Since, DateTimeOffset GraceFrom);

/// <summary>
/// One check's answer: what to do, the clock to keep for the next check (null: not stalled), and why.
/// </summary>
internal sealed record StallDecision(StallAction Action, StallClock? Clock, string Why);

/// <summary>
/// A deliverable's stall state as the screens show it.
/// <paramref name="StalledSince"/>: since when the watcher has seen it at a dead end (null: not now).
/// <paramref name="Nudges"/>: the automatic nudges to its Manager in the last two hours (the cap counts these).
/// <paramref name="Raised"/>: it was raised to the person and nothing has moved since.
/// </summary>
public sealed record DeliverableStall(long Deliverable, DateTimeOffset? StalledSince, int Nudges, DateTimeOffset? LastNudgeAt, bool Raised, DateTimeOffset? RaisedAt)
{
    /// <summary>Since when it is shown as stalled: the stall's first sight, else (after a restart) its raise or its last nudge.</summary>
    public DateTimeOffset? Since => StalledSince ?? RaisedAt ?? LastNudgeAt;

    /// <summary>
    /// The stall in plain words for the Concierge, times local with the zone named: "stalled since 2026-12-08 10:02 (America/New_York), nudged automatically
    /// (2 times in the last 2h), raised to the person (Needs you)".
    /// </summary>
    public string Words() =>
        "stalled" + (Since is { } at ? $" since {Concierge.ConciergeTime.Text(at)}" : "")
        + (Nudges > 0 ? $", nudged automatically ({Nudges} time{(Nudges == 1 ? "" : "s")} in the last {DeliverableStallRules.NudgeWindow.TotalHours:0}h)" : "")
        + (Raised ? ", raised to the person (Needs you)" : "");
}

/// <summary>A deliverable shown as stalled, with its team (the gate-free read the screens and the Concierge use).</summary>
public sealed record StallShown(long TeamId, string Team, DeliverableStall State);

/// <summary>
/// A deliverable raised to the person as stalled: one Needs you entry. <paramref name="Title"/> is the raise's own line
/// ("Team X: deliverable N stalled", the message in the thread); the entry shows <paramref name="DeliverableTitle"/> (the
/// deliverable's own title) with <paramref name="Why"/> (one sentence) and <paramref name="ExpiresAt"/> (when it expires
/// unless something happens; null when it cannot expire now), and the team's name once.
/// </summary>
public sealed record StallRaise(long TeamId, string Team, long Deliverable, DateTimeOffset At, string Title,
    string DeliverableTitle = "", string Why = "", DateTimeOffset? ExpiresAt = null, DateTimeOffset? NudgedAt = null);

/// <summary>
/// The rules of the stall watcher, as pure functions of what they are given: the facts seen, the deliverable's thread
/// (its nudges and raise are messages in it, found by their markers) and the times. Nothing here keeps or changes state.
/// </summary>
internal static class DeliverableStallRules
{
    /// <summary>The payload marker of an automatic nudge (an instruction to the Manager).</summary>
    public const string NudgeMarker = "stallNudge";

    /// <summary>The payload marker of a raise to the person.</summary>
    public const string RaiseMarker = "stallRaised";

    /// <summary>The raise's message type: on the log for the record; nobody subscribes to it, so it wakes nobody.</summary>
    public const string StalledType = "deliverable.stalled";

    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(5);
    public const int MinGraceMinutes = 1, MaxGraceMinutes = 240;

    /// <summary>At most this many automatic nudges per deliverable in <see cref="NudgeWindow"/>.</summary>
    public const int MaxNudges = 4;

    public static readonly TimeSpan NudgeWindow = TimeSpan.FromHours(2);

    public static string NudgeText(long deliverable) =>
        $"Deliverable {deliverable} has nothing in motion: no member is running, nothing is queued, nothing waits on the person. " +
        "Continue it, declare it complete (deliverable_complete), or say why it should stop (blocked / needs_decision).";

    public static string RaiseTitle(string team, long deliverable) => $"Team {team}: deliverable {deliverable} stalled";

    /// <summary>What the log and Needs you say of members that cannot receive (without the full stop).</summary>
    public static string CannotReceiveWords(IReadOnlyList<string> members) =>
        members.Count == 1
            ? $"{members[0]} cannot receive messages because its read position is past the end of the message log, and restarting Yawble corrects it"
            : $"{string.Join(", ", members.Take(members.Count - 1))} and {members[^1]} cannot receive messages because their read positions are past the end of the message log, and restarting Yawble corrects it";

    public static bool IsNudge(Message m) =>
        m.Source == MessageTypes.HostSource && m.Payload.Contains($"\"{NudgeMarker}\":true", StringComparison.Ordinal);

    public static bool IsRaise(Message m) =>
        m.Type == StalledType && m.Payload.Contains($"\"{RaiseMarker}\":true", StringComparison.Ordinal);

    /// <summary>
    /// Something moved in the thread after <paramref name="seq"/>: any message but the watcher's own, the expiry warning,
    /// the idle offer, and the Manager's own run reports (its run ending or its progress lines move nothing by themselves).
    /// </summary>
    public static bool MovedSince(IReadOnlyList<Message> thread, long seq, string? manager) =>
        thread.Any(m => m.Seq > seq && !Quiet(m, manager));

    private static bool Quiet(Message m, string? manager) =>
        IsNudge(m) || IsRaise(m) || m.Type == BusEngine.DeliverableExpiring
        || (m.Source == MessageTypes.HostSource && m.Payload.Contains($"\"{BusEngine.IdleOfferMarker}\":true", StringComparison.Ordinal))
        || (manager is not null && string.Equals(m.Source, manager, StringComparison.OrdinalIgnoreCase)
            && m.Type is MessageTypes.Completed or MessageTypes.Failed or MessageTypes.Progress);

    /// <summary>The newest raise, when nothing has moved since it; null otherwise.</summary>
    public static Message? StandingRaise(IReadOnlyList<Message> thread, string? manager) =>
        thread.LastOrDefault(IsRaise) is { } r && !MovedSince(thread, r.Seq, manager) ? r : null;

    /// <summary>The nudges sent in the window ending at <paramref name="now"/>.</summary>
    public static IReadOnlyList<Message> NudgesInWindow(IReadOnlyList<Message> thread, DateTimeOffset now) =>
        [.. thread.Where(m => IsNudge(m) && m.OccurredAt > now - NudgeWindow)];

    /// <summary>
    /// The newest nudge, when the Manager's run after it has ended (its run's completed or failed row) and nothing else
    /// moved since: the run left the same dead end.
    /// </summary>
    public static Message? AnsweredNudge(IReadOnlyList<Message> thread, string? manager)
    {
        if (manager is null || thread.LastOrDefault(IsNudge) is not { } nudge) return null;
        if (MovedSince(thread, nudge.Seq, manager)) return null;
        return thread.Any(m => m.Seq > nudge.Seq && string.Equals(m.Source, manager, StringComparison.OrdinalIgnoreCase)
            && m.Type is MessageTypes.Completed or MessageTypes.Failed) ? nudge : null;
    }

    /// <summary>
    /// A question or a blocked report in the thread waits on the person: a needs_decision nobody answered
    /// (<see cref="DeliverableIdleness.OpenQuestion"/>), or a blocked report with no word from the person after it.
    /// </summary>
    public static bool WaitsOnPerson(IReadOnlyList<Message> thread) =>
        DeliverableIdleness.OpenQuestion(thread) is not null
        || (thread.LastOrDefault(m => m.Type == MessageTypes.Blocked) is { } blocked
            && !thread.Any(m => m.Seq > blocked.Seq && m.Source == MessageTypes.PersonSource));

    /// <summary>
    /// One check of one open deliverable as of <paramref name="now"/>.
    /// <list type="bullet">
    /// <item>Not at a dead end: nothing to do, and the stall clock stops.</item>
    /// <item>Raised already and nothing moved since: nothing (never loops).</item>
    /// <item>The Manager's run after the last nudge ended and left the same dead end: raise.</item>
    /// <item>Within the grace period (since the stall was first seen, or since the last nudge of this stall): nothing yet.</item>
    /// <item>Fewer than <see cref="MaxNudges"/> nudges in the last <see cref="NudgeWindow"/>: nudge (the grace period starts again).</item>
    /// <item>Otherwise: raise.</item>
    /// </list>
    /// <paramref name="manager"/> is the team's Manager's subscriber ("Team/Name"); null when the team has none (raised, not nudged).
    /// </summary>
    public static StallDecision Decide(StallFacts facts, IReadOnlyList<Message> thread, string? manager, StallClock? clock,
        DateTimeOffset now, TimeSpan grace)
    {
        var blockers = facts.Blockers();
        if (blockers.Count != 0) return new(StallAction.None, null, "in motion: " + string.Join(", ", blockers));
        var kept = clock ?? new StallClock(now, now);
        if (StandingRaise(thread, manager) is { } raise)
            return new(StallAction.None, kept, $"raised at {Iso(raise.OccurredAt)}; nothing moved since");
        // A nudge would be passed over like everything else sent to that member: after the grace period, the person.
        if (facts.CannotReceive is not null)
        {
            return now - kept.GraceFrom < grace
                ? new(StallAction.None, kept, $"stalled since {Iso(kept.Since)}, within the grace period")
                : new(StallAction.Raise, kept, $"stalled since {Iso(kept.Since)}; no nudge, a member cannot receive it");
        }
        if (AnsweredNudge(thread, manager) is { } answered)
            return new(StallAction.Raise, kept, $"the Manager's run after the nudge at {Iso(answered.OccurredAt)} left the same dead end");
        if (now - kept.GraceFrom < grace) return new(StallAction.None, kept, $"stalled since {Iso(kept.Since)}, within the grace period");
        if (manager is null) return new(StallAction.Raise, kept, $"stalled since {Iso(kept.Since)}; the team has no Manager to nudge");
        var nudges = NudgesInWindow(thread, now).Count;
        if (nudges < MaxNudges)
            return new(StallAction.Nudge, kept with { GraceFrom = now }, $"stalled since {Iso(kept.Since)}; nudge {nudges + 1} of {MaxNudges} in {NudgeWindow.TotalHours:0}h");
        return new(StallAction.Raise, kept, $"stalled since {Iso(kept.Since)}; {nudges} nudges in the last {NudgeWindow.TotalHours:0}h");
    }

    /// <summary>The state the screens show, from the thread and the stall start kept by the watcher.</summary>
    public static DeliverableStall StateOf(long deliverable, IReadOnlyList<Message> thread, string? manager, StallClock? clock, DateTimeOffset now)
    {
        var nudges = NudgesInWindow(thread, now);
        var raise = StandingRaise(thread, manager);
        return new DeliverableStall(deliverable, clock?.Since, nudges.Count, thread.LastOrDefault(IsNudge)?.OccurredAt, raise is not null, raise?.OccurredAt);
    }

    /// <summary>
    /// Whether the screens show it as stalled: its raise stands, or its Manager was nudged in the last two hours and nothing
    /// has moved since that nudge (a run that only reports back moves nothing). Within the grace period, before any nudge, it
    /// is not shown; nor once the nudge (or the person) got something going.
    /// </summary>
    public static bool Shown(DeliverableStall state, IReadOnlyList<Message> thread, string? manager) =>
        state.Raised || (state.Nudges > 0 && thread.LastOrDefault(IsNudge) is { } nudge && !MovedSince(thread, nudge.Seq, manager));

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
