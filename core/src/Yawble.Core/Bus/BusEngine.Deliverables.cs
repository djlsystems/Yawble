using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Triggers;

namespace Yawble.Core.Bus;

/// <summary>A deliverable as the person sees it in a team's list (bus.deliverables).</summary>
/// <param name="State">open, completed (declared done), closed (by a person) or expired (by the app). New work after any of them reopens it.</param>
/// <param name="Undeclared">Open, with nothing running, queued or waiting to be woken: nobody is working it.</param>
/// <param name="Busy">What is still working it, in words ("Ada is running").</param>
/// <param name="EndedAt">When it ended (null while open): an expired one's last real activity, not the expiry time.</param>
/// <param name="ExpiredAt">When the app expired it (state expired only).</param>
/// <param name="ExpiresAt">When it will expire if nothing happens (open and idle only; null while something works it or is due to).</param>
/// <param name="ExpiryWarning">The warning given for a deliverable that waits on the person's answer ("#12 will expire tomorrow; ...").</param>
/// <param name="Question">The question an open deliverable waits on the person's answer to (its needs-decision message, as bus.decisions' id); null when none.</param>
/// <param name="WaitingOnYou">Open, and the next move is the person's: a question waits on their answer, or a Manager or member is blocked on them with no word from them since. The team header and the bell say "Waiting on you" from it.</param>
/// <param name="Time">Its overall time (created to its end, or now while open) and where that time went; null without a board.</param>
/// <param name="RetroOf">A Manager's retrospective: the completed deliverable it looks back on (its root's retroOf); null for any other.</param>
public sealed record DeliverableSummary(
    long Id, string Title, string? Owner, string State, bool Undeclared, IReadOnlyList<string> Busy, string? Ending,
    DateTimeOffset StartedAt, DateTimeOffset LastAt, int Messages,
    DateTimeOffset? EndedAt = null, DateTimeOffset? ExpiredAt = null, DateTimeOffset? ExpiresAt = null, string? ExpiryWarning = null, long? Question = null,
    Board.TimeSummary? Time = null, long? RetroOf = null, bool WaitingOnYou = false);

/// <summary>A team's deliverables as listed, and how many ended ones the list leaves out (outside its newest few, or past the safety limit of a range).</summary>
public sealed record DeliverableListing(IReadOnlyList<DeliverableSummary> Items, int LeftOut)
{
    /// <summary>The most ended deliverables one range returns.</summary>
    public const int RangeCap = 1000;
}

/// <summary>
/// The person's hold on a deliverable: see each one's state, close one, stop what
/// runs in it, nudge it back to life. And the two ways the app keeps a deliverable from being forgotten: a Manager whose
/// own run the app's shutdown cut off is woken once at the next start, and an owner that ends its run with the
/// deliverable open and nobody else working it is told so once.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>Marks the one idle offer of a deliverable (the idleDeliverableOffer payload marker).</summary>
    public const string IdleOfferMarker = "idleDeliverableOffer";

    /// <summary>Marks the wake a Manager gets after its run in the deliverable was cut off by the app stopping.</summary>
    public const string RestartWakeMarker = "restartWake";

    /// <summary>
    /// A team's deliverables, newest activity first: the newest <paramref name="limit"/>, and every open one however old,
    /// so an open deliverable nobody is working is never cut off a list. Under the gate: what the Concierge, the
    /// companion's tools and the health checks read.
    /// </summary>
    /// <remarks><paramref name="time"/>: with each one's time (from the board); false for readers that do not show it.</remarks>
    public Task<IReadOnlyList<DeliverableSummary>> DeliverablesAsync(string team, int limit = 30, CancellationToken ct = default, bool time = true) =>
        WithGate(() =>
        {
            var now = _store.Clock.GetUtcNow();
            return _reads.DeliverablesOf(_store, [.. LiveRuns], r => _lease.ActivityOf(r, now), team, limit, now, time);
        }, ct);

    /// <summary>
    /// The same list with how many ended ones it leaves out, and a time range (from inclusive, to exclusive) to read instead of
    /// the newest few: every one that ended in it, and every open one. <paramref name="rangeCap"/> is the safety limit on ended ones.
    /// </summary>
    public Task<DeliverableListing> DeliverableListingAsync(string team, int limit, (DateTimeOffset From, DateTimeOffset To)? range, CancellationToken ct = default, int rangeCap = DeliverableListing.RangeCap) =>
        WithGate(() =>
        {
            var now = _store.Clock.GetUtcNow();
            return _reads.Listing(_store, [.. LiveRuns], r => _lease.ActivityOf(r, now), team, limit, now, true, true, range, rangeCap);
        }, ct);

    /// <summary>The reason a run stopped by its deliverable's close records (and its member's card shows).</summary>
    public const string ClosedReason = "the deliverable was closed";

    /// <summary>The reason a run stopped by its deliverable's expiry records.</summary>
    public const string ExpiredReason = "the deliverable expired";

    /// <summary>
    /// A person closes a deliverable: it ends without being declared complete, and its work ends with it. In one
    /// transaction its pending wakes are cancelled and every delivery queued in it (for any member) is dropped, with the
    /// queue places they alone held; then each run working it is stopped, recorded as stopped with
    /// <see cref="ClosedReason"/>. The closed message carries the counts (wakesCancelled, queuedDropped, runsStopped).
    /// From the close on, a stopped run's tool calls are refused (they would reopen it), and the scheduler starts nothing
    /// queued before the end (<see cref="DropEndedWork"/>). New work from the person (a tell, an answer, a nudge) reopens it.
    /// </summary>
    public Task<Message> CloseDeliverableAsync(string team, long correlation, string? reason, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var teamId = TeamId(team);
            EnsureTeamDeliverable(teamId, correlation);
            if (_store.DeliverableEnded(correlation)) throw new BusRefusal("already_ended", "this deliverable has already ended");
            var running = RunsWorking(correlation);
            var m = _store.InTransaction(() =>
            {
                var cancelled = _store.CancelWakes(correlation);
                var dropped = _store.DropQueuedWorkOf(correlation);
                return Publish(new NewMessage(MessageTypes.DeliverableClosed,
                    JsonSerializer.Serialize(new
                    {
                        team, reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), wakesCancelled = cancelled,
                        queuedDropped = dropped, runsStopped = running.Count,
                    }),
                    MessageTypes.PersonSource, correlation));
            });
            // Cancelled only once the end is recorded: a failed close stops nothing.
            Stop(running, ClosedReason);
            Log($"deliverable {correlation} of {team}: closed by the person; {running.Count} run(s) stopped");
            RetroAfterEndUnderGate(teamId, correlation);
            return m;
        }, ct);

    /// <summary>Stops every run of the team working this deliverable (each is recorded as stopped). The number stopped.</summary>
    public Task<int> StopDeliverableAsync(string team, long correlation, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var teamId = TeamId(team);
            EnsureTeamDeliverable(teamId, correlation);
            var runs = RunsWorking(correlation).Where(a => a.Context.Member.TeamId == teamId).ToList();
            Stop(runs, StoppedReason);
            Log($"deliverable {correlation} of {team}: stop requested for {runs.Count} run(s)");
            return runs.Count;
        }, ct);

    // ------------------------------------------------------------------ the work of an ended deliverable

    /// <summary>The active runs working a deliverable. Under the gate.</summary>
    private List<ActiveRun> RunsWorking(long correlation) => [.. _active.Values.Where(a => a.Context.Correlation == correlation)];

    /// <summary>Asks each run to stop, recording <paramref name="reason"/> as why it ended. Under the gate.</summary>
    private void Stop(IEnumerable<ActiveRun> runs, string reason)
    {
        foreach (var a in runs)
        {
            _stopRequested[a.Context.RunId] = reason;
            a.Cancel.Cancel();
        }
    }

    /// <summary>The expiry sweep's stop (under the gate): the runs working the deliverable stop with <paramref name="reason"/>.</summary>
    private int StopRunsOfEnded(long correlation, string reason)
    {
        var runs = RunsWorking(correlation);
        Stop(runs, reason);
        return runs.Count;
    }

    /// <summary>Whether the run was stopped because its deliverable was closed or expired (the reason), else null.</summary>
    private string? EndedDeliverableStop(long runId) =>
        _stopRequested.TryGetValue(runId, out var why) && why is ClosedReason or ExpiredReason ? why : null;

    /// <summary>
    /// A run of a closed or expired deliverable that is still finishing acts no more: a tell would reopen the deliverable,
    /// a hand-back would wake the Manager in it. Called with every tool's run check, under the gate.
    /// </summary>
    private void EnsureDeliverableNotEnded(RunContext run)
    {
        if (EndedDeliverableStop(run.RunId) is not { } why) return;
        var ended = why == ClosedReason ? "this deliverable was closed" : "this deliverable expired";
        throw new BusRefusal("deliverable_ended", $"{ended}; your run is being stopped and nothing more is sent from it. End your turn, do not retry");
    }

    /// <summary>
    /// A run stopped by its deliverable's end that the runner reported failed in its own words (a cut-off agent, one
    /// that never started) is recorded as stopped with the end's reason, and so is never retried.
    /// </summary>
    private RunResult? EndedDeliverableResult(RunContext run, RunResult? result) =>
        result is { Succeeded: false } && EndedDeliverableStop(run.RunId) is { } why
            ? result with { Reason = why, FailureClass = FailureClasses.Stopped }
            : result;

    /// <summary>
    /// Before a queued run starts (under the gate, in the admission's transaction): the member's undelivered work of a
    /// deliverable the person closed or the app expired is dropped when it was queued before that end, or when the
    /// deliverable is still ended (what a stopped run sent as it ended). Work after a reopening (the person's new tell
    /// or answer) runs. One row read per deliverable in the batch. What is left, in order.
    /// </summary>
    private List<BusStore.PendingRow> DropEndedWork(IReadOnlyList<BusStore.PendingRow> unstarted)
    {
        var ends = new Dictionary<long, (long EndSeq, bool StillEnded)?>();
        var kept = new List<BusStore.PendingRow>(unstarted.Count);
        var dropped = 0;
        foreach (var row in unstarted)
        {
            if (!ends.TryGetValue(row.Correlation, out var end)) ends[row.Correlation] = end = _store.StoppingEndOf(row.Correlation);
            if (end is { } e && (e.StillEnded || row.Seq < e.EndSeq))
            {
                _store.DropPending(row.Subscriber, row.Seq);
                dropped++;
                continue;
            }
            kept.Add(row);
        }
        if (dropped > 0)
        {
            Log($"{dropped} queued delivery(ies) dropped: their deliverable was closed or expired");
            Signal(); // the admission that started nothing gives its place to the next entry
        }
        return kept;
    }

    /// <summary>A person nudges a quiet deliverable: its Manager is told to pick it up (joins the thread; reopens it).</summary>
    public async Task<Message> NudgeDeliverableAsync(string team, long correlation, string? note = null, CancellationToken ct = default)
    {
        string managerName;
        await _gate.WaitAsync(ct);
        try
        {
            var teamId = TeamId(team);
            EnsureTeamDeliverable(teamId, correlation);
            managerName = _store.TeamMembers(teamId).Single(m => m.Role == MemberRole.Manager).Name;
        }
        finally
        {
            ReleaseGate();
        }
        var text = "A person nudged this deliverable back to life. Look at everything under this thread (deliverable_show) and either " +
            "continue the work, declare it complete with deliverable_complete, or say why it should stop (blocked or needs_decision)." +
            (string.IsNullOrWhiteSpace(note) ? "" : $"\n\nThey added: {note.Trim()}");
        return await PersonTellAsync(team, managerName, text, correlation, ct, new JsonObject { ["nudge"] = true });
    }

    /// <summary>deliverable_show: one deliverable's messages, oldest first, when it is the caller's team's.</summary>
    internal Task<IReadOnlyList<Message>> DeliverableShowAsync(RunContext run, long correlation, CancellationToken ct) =>
        WithGate<IReadOnlyList<Message>>(() =>
        {
            if (TeamOf(correlation) != run.Member.TeamId) return [];
            return _store.Deliverable(correlation);
        }, ct);

    // ------------------------------------------------------------------ keeping deliverables from being forgotten

    /// <summary>
    /// After restart recovery: a Manager whose own run was cut off has nothing that would wake it again (it is never
    /// woken by its own rows). Woken once, when the deliverable is still open and nothing is already waiting for it there.
    /// </summary>
    private void WakeCutOffManagers(IReadOnlyList<(MemberRef Member, Message Failed)> interrupted)
    {
        foreach (var (member, failed) in interrupted)
        {
            if (member.Role != MemberRole.Manager || _store.DeliverableEnded(failed.CorrelationId)) continue;
            if (_store.Pending(member.Qualified).Any(p => p.Correlation == failed.CorrelationId)) continue;
            var text = "Your last run in this deliverable was cut off: the app stopped while it was running. Nothing else is queued " +
                "for you here, so nothing would wake you again. Look at everything under this thread (deliverable_show) and carry on " +
                "from where it stopped.";
            _store.Append(new NewMessage(MessageTypes.Instruction(member), BatchText.InstructionPayload(text, new JsonObject { [RestartWakeMarker] = true }),
                MessageTypes.HostSource, failed.Seq));
            Log($"deliverable {Shown(member.TeamId, Teams.IdentKind.Deliverable, failed.CorrelationId)}: woke {member.Qualified}, whose run the stop cut off");
        }
    }

    /// <summary>
    /// The idle offer: the deliverable's owner or its team's Manager ended a run that went
    /// well, the deliverable is still open, and nothing else works it: nothing running, nothing queued or waiting to be delivered in it, no wake asked
    /// for. Told once per message from the person in the deliverable, to declare it complete or say what it waits on. A trigger's own deliverable is
    /// left to the trigger's wake choice.
    /// </summary>
    private readonly List<RunContext> _endedRuns = [];

    /// <summary>The idle reminders of the runs that ended well since the last pass (true when one was sent).</summary>
    private bool OfferIdleReminders()
    {
        if (_endedRuns.Count == 0) return false;
        var sent = false;
        foreach (var run in _endedRuns.ToArray()) sent |= OfferIfIdle(run);
        _endedRuns.Clear();
        return sent;
    }

    private bool OfferIfIdle(RunContext run)
    {
        var correlation = run.Correlation;
        if (!_options.IdleOffer || WakeManagerPolicy.OfRun(run.Items) is not null) return false;
        // A deliverable a trigger started is left to the trigger's wake choice, whoever's run ends in it.
        if (_store.Find(correlation) is { } root && root.Source.StartsWith(TriggerSourcePrefix, StringComparison.Ordinal)) return false;
        var manager = _store.TeamMembers(run.Member.TeamId).SingleOrDefault(m => m.Role == MemberRole.Manager);
        var owner = OwnerOf(correlation) ?? manager;
        // Told to whoever ended the last run, when that is the owner or the Manager (who may declare on its behalf):
        // a member's run that ends wakes the Manager, so the Manager is usually the last one working it.
        if (owner is null || (run.Member.Id != owner.Id && run.Member.Id != manager?.Id)) return false;
        if (_store.DeliverableEnded(correlation)) return false;
        var thread = _store.Deliverable(correlation);
        // Once per word from the person: an offer already made since the person's last message in this deliverable is not
        // made again (an owner that ignores it is not nagged), but a deliverable the person picked up again (an answer, a
        // new instruction) gets its own chance, or it could stall silently after the first offer was spent.
        var lastPerson = thread.LastOrDefault(m => m.Source == MessageTypes.PersonSource)?.Seq ?? 0;
        if (thread.Any(m => m.Seq > lastPerson && m.Payload.Contains($"\"{IdleOfferMarker}\":true", StringComparison.Ordinal))) return false;
        // It already waits on the person: a question nobody has answered yet. Reminding the owner only makes it ask again.
        if (thread.Any(q => q.Type == MessageTypes.NeedsDecision && !DecisionAnswers.IsAnswered(q, thread))) return false;
        if (Busy(run.Member, correlation, watcher: null).Count != 0) return false;
        if (_store.Pending(run.Member.Qualified).Any(p => p.Correlation == correlation && !p.Started)) return false;
        if (_store.OpenWakes(correlation) != 0) return false;
        if (_options.DepthLimit > 0 && thread.Max(m => m.Depth) + 1 > _options.DepthLimit) return false;
        var text = "This deliverable is open and nobody is working it. Every member has finished, nothing is queued, and no wake is " +
            "set: this was the last wake it would get. Do one of these now, in this order:\n" +
            "- if the brief has work left, plan the next cards and tell idle members now (a stage or milestone ending is not " +
            "a reason to stop when the brief says what comes next);\n" +
            $"- if the work is done, call deliverable_complete with what was delivered {ReminderNote(run.Member.TeamId)};\n" +
            "- call blocked or needs_decision only if you need a decision from the person that the brief does not answer - " +
            "quote the line of the brief that leaves it open (or name the file to review or the reply you wait on).\n" +
            "Do not simply end your turn again. You are told this once per deliverable.";
        _store.Append(new NewMessage(MessageTypes.Instruction(run.Member), BatchText.InstructionPayload(text, new JsonObject { [IdleOfferMarker] = true }),
            MessageTypes.HostSource, run.Items[^1].Seq));
        Log($"deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, correlation)}: idle offer to {run.Member.Qualified}");
        return true;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The team's writable repositories by pull request setting; with no team repositories, none (so today's words).</summary>
    internal (IReadOnlyList<string> Auto, IReadOnlyList<string> Never) PullRequestModesOf(long teamId) =>
        Repos?.PullRequestModesOf(teamId) ?? ([], []);

    private string ReminderNote(long teamId)
    {
        var (auto, never) = PullRequestModesOf(teamId);
        return Teams.RepoPullRequests.ReminderNote(auto, never);
    }

    /// <summary>The team whose member the deliverable's root addressed, or whose member sent its first message.</summary>
    private long? TeamOf(long correlation)
    {
        if (OwnerOf(correlation) is { } owner) return owner.TeamId;
        var first = _store.Deliverable(correlation).FirstOrDefault(m => _store.MemberBySubscriber(m.Source) is not null);
        return first is null ? null : _store.MemberBySubscriber(first.Source)!.TeamId;
    }

    /// <summary>
    /// The person adds to one of <paramref name="team"/>'s open deliverables: the instruction is told to its Manager inside that
    /// deliverable (no new one is rooted). Refused (<c>no_such_deliverable</c>) when the deliverable is not the team's, and
    /// (<c>deliverable_not_open</c>) when it has ended: telling an ended one would reopen it, which only the reply to a question
    /// or a plain new tell does on purpose.
    /// </summary>
    public async Task<Message> PersonTellOpenDeliverableAsync(string team, string member, string text, long correlation, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureTeamDeliverable(TeamId(team), correlation);
            if (_store.DeliverableEnded(correlation))
                throw new BusRefusal("deliverable_not_open", $"deliverable {correlation} is not open (it has ended); tell the Manager without a deliverableId to start a new one");
        }
        finally
        {
            ReleaseGate();
        }
        return await PersonTellAsync(team, member, text, correlation, ct);
    }

    private void EnsureTeamDeliverable(long teamId, long correlation)
    {
        if (TeamOf(correlation) != teamId) throw new BusRefusal("no_such_deliverable", $"deliverable {correlation} is not this team's");
    }
}
