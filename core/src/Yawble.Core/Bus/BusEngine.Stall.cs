using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>
/// The engine's side of the stall watcher (<see cref="DeliverableStallWatch"/>): what keeps a team in motion, read from
/// the engine's runs, queue and sessions and from the asks, host runs and script runs of the team; the reads the screens
/// use; and the grace period setting.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The stall watcher, called under the gate.</summary>
    private readonly DeliverableStallWatch _stall;

    /// <summary>Whether a script run of the team is in progress (set by the core; null: none ever is).</summary>
    public Func<long, bool>? ScriptRunGoing { get; set; }

    /// <summary>Whether a deliverable has a card In Progress on the board (set by the core; null: none is known).</summary>
    public Func<long, bool>? HasOpenCard
    {
        get => _stall.HasOpenCard;
        set => _stall.HasOpenCard = value;
    }

    /// <summary>Whether a card is on the board's Done lane (set by the core; null: none is known).</summary>
    public Func<long, bool>? CardIsDone
    {
        get => _stall.CardIsDone;
        set => _stall.CardIsDone = value;
    }

    /// <summary>
    /// Called (under the gate: it must not call back into the bus) once per raise to the person, after it is recorded:
    /// the core tells the screens that Needs you changed.
    /// </summary>
    public Action<StallRaise>? StallRaised
    {
        get => _stall.Raised;
        set => _stall.Raised = value;
    }

    /// <summary>
    /// What keeps the team in motion now, as the stall watcher reads it: its members' runs, sessions, queue places and
    /// undelivered work, its asks and host task approvals waiting for the person, its host task runs and script runs, a
    /// pause, and whether any run slot is free. Under the gate.
    /// </summary>
    private IReadOnlySet<string> PendingRequestIds(long teamId)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in NetworkAsks?.Asks(pendingOnly: true, teamId) ?? []) { ids.Add($"host:{a.Id}"); ids.Add($"network:{a.Id}"); }
        foreach (var a in ToolAsks?.Asks(openOnly: true, teamId) ?? []) ids.Add($"tool:{a.Id}");
        foreach (var a in FolderAsks?.Asks(openOnly: true, teamId) ?? []) ids.Add($"folder:{a.Id}");
        foreach (var a in Integrations?.Asks(teamId, pendingOnly: true) ?? []) ids.Add($"ask:{a.Id}");
        return ids;
    }

    /// <summary>Whether a run of this deliverable is going, or an instruction in it waits to be delivered or runs (under the gate). Other deliverables' work does not count.</summary>
    private bool DeliverableWorked(long deliverable) =>
        _active.Values.Any(a => a.Context.Correlation == deliverable) || _store.Pending().Any(p => p.Correlation == deliverable);

    private StallFacts TeamStallFacts(long teamId)
    {
        var members = _store.TeamMembers(teamId);
        var ids = members.Select(m => m.Id).ToHashSet();
        var subscribers = members.Select(m => m.Qualified).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hostTaskAsks = Integrations?.HostTasks?.Service.Store.PendingAsks(teamId).Count ?? 0;
        // A host task's approval is an integration ask too (integration_asks with a task): counted once, as its own kind.
        var asks = (Integrations?.PendingCount(teamId) ?? 0) - hostTaskAsks
            + (NetworkAsks?.Asks(pendingOnly: true, teamId).Count ?? 0)
            + (ToolAsks?.Asks(openOnly: true, teamId).Count ?? 0)
            + (FolderAsks?.Asks(openOnly: true, teamId).Count ?? 0);
        return new StallFacts
        {
            MemberRunning = _active.Values.Any(a => ids.Contains(a.Context.Member.Id)) || _sessions.Keys.Any(ids.Contains),
            RunQueued = _store.Queue().Any(q => ids.Contains(q.MemberId))
                || _store.Pending().Any(p => subscribers.Contains(p.Subscriber))
                || _sessionWaiters.Values.Any(w => ids.Contains(w.Member.Id))
                || _notStartedUntil.Keys.Any(ids.Contains),
            PendingAsk = asks > 0,
            HostTaskApproval = hostTaskAsks > 0,
            HostRun = _store.HostRunsNow().Any(r => r.TeamId == teamId),
            ScriptRun = ScriptRunGoing?.Invoke(teamId) == true,
            TeamPaused = _store.HeldTeams().Contains(teamId),
            NoFreeSlot = SlotsInUse >= Math.Max(1, _options.MaxConcurrentAgents()),
        };
    }

    /// <summary>
    /// One deliverable's stall state (the read the screens use): since when it has been at a dead end (null: it is not
    /// now), the automatic nudges in the last two hours, and whether it was raised to the person with nothing moved
    /// since. Null when there is no such deliverable.
    /// </summary>
    public Task<DeliverableStall?> StallOfAsync(long correlation, CancellationToken ct = default) =>
        WithGate<DeliverableStall?>(() =>
        {
            if (TeamOf(correlation) is not { } teamId) return null;
            var manager = _store.TeamMembers(teamId).FirstOrDefault(m => m.Role == MemberRole.Manager);
            return _stall.StallOf(correlation, manager?.Qualified, _store.Clock.GetUtcNow());
        }, ct);

    /// <summary>
    /// The deliverables raised to the person as stalled and standing at the watcher's last check (the Needs you entries),
    /// oldest first. Never waits for the gate: app.overview answers while it is held.
    /// </summary>
    public IReadOnlyList<StallRaise> StallRaises() => _stall.Raises();

    /// <summary>Called (under the gate: it must not call back into the bus) once per deliverable newly blocked on the person: the core tells the screens that Needs you changed.</summary>
    public Action<BlockedOnPerson>? BlockedRaised
    {
        get => _stall.BlockedRaised;
        set => _stall.BlockedRaised = value;
    }

    /// <summary>
    /// The open deliverables a Manager or member is blocked on the person for, at the watcher's last check, oldest first (the
    /// Needs you entries with the ask and the files to review). A question (needs_decision) is its own entry, not here.
    /// Never waits for the gate.
    /// </summary>
    public IReadOnlyList<BlockedOnPerson> BlockedOnPersonNow() => _stall.Blocked();

    /// <summary>
    /// The person's reply to a deliverable blocked on them: the team's Manager is told it, in the deliverable (which wakes it,
    /// and settles the entry). Refused when the text is empty, the deliverable is not the team's, or it is not blocked on the person.
    /// </summary>
    public async Task<Message> ReplyToBlockedAsync(string team, long correlation, string reply, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reply)) throw new BusRefusal("empty_reply", "say what to tell the Manager");
        BlockedOnPerson entry;
        string managerName;
        await _gate.WaitAsync(ct);
        try
        {
            var teamId = TeamId(team);
            EnsureTeamDeliverable(teamId, correlation);
            managerName = _store.TeamMembers(teamId).Single(m => m.Role == MemberRole.Manager).Name;
            entry = _stall.BlockedEntryOf(teamId, team, correlation, managerName, _store.Clock.GetUtcNow())
                ?? throw new BusRefusal("not_blocked", "this deliverable is not waiting on your reply");
        }
        finally
        {
            ReleaseGate();
        }
        var text = $"The person replied to {entry.Member}'s blocked report (\"{Clip(entry.Ask)}\"):\n\n{reply.Trim()}";
        var sent = await PersonTellAsync(team, managerName, text, correlation, ct, new JsonObject { [NeedsYouRules.ReplyMarker] = true });
        await WithGate(() => { _stall.ForgetBlocked(correlation); return 0; }, ct);
        return sent;
    }

    private static string Clip(string s) => s.Length <= 200 ? s : s[..199] + "…";

    /// <summary>
    /// The deliverables at a dead end at the watcher's last check, with when it first saw each (the team row's "stalled
    /// since"). Never waits for the gate.
    /// </summary>
    public IReadOnlyDictionary<long, DateTimeOffset> StalledNow() => _stall.Stalled();

    /// <summary>
    /// The deliverables shown as stalled at the watcher's last check: still at a dead end with nothing moved since its
    /// Manager's last nudge (in the last two hours), or with its raise to the person standing
    /// (<see cref="DeliverableStallRules.Shown"/>). Within the grace period, before any nudge, a deliverable is not in it.
    /// By deliverable; never waits for the gate (deliverables.list and app.overview read it).
    /// </summary>
    public IReadOnlyDictionary<long, StallShown> StallsNow() => _stall.ShownNow();

    /// <summary>The grace period in force, in minutes (the default 5 when none is kept).</summary>
    public Task<int> StallGraceMinutesAsync(CancellationToken ct = default) =>
        WithGate(() => (int)DeliverableStallWatch.GraceOf(_store).TotalMinutes, ct);

    /// <summary>Keeps the grace period (1-240 minutes); null goes back to the default. Returns the value now in force.</summary>
    public Task<int> SetStallGraceMinutesAsync(int? minutes, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (minutes is { } m && m is < DeliverableStallRules.MinGraceMinutes or > DeliverableStallRules.MaxGraceMinutes)
                throw new BusRefusal("bad_minutes", $"the stall grace period must be {DeliverableStallRules.MinGraceMinutes} to {DeliverableStallRules.MaxGraceMinutes} minutes");
            _store.SetStallGraceMinutes(minutes);
            var now = (int)DeliverableStallWatch.GraceOf(_store).TotalMinutes;
            Log($"stalled deliverables are nudged after {now} minute(s) with nothing in motion");
            return now;
        }, ct);

    /// <summary>Checks every open deliverable as of <paramref name="now"/> (tests call it with their own clock). The nudges and raises made.</summary>
    public Task<int> CheckStallsAsync(DateTimeOffset now, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var fired = _stall.Check(now);
            if (fired > 0)
            {
                Pump();
                Schedule();
            }
            return fired;
        }, ct);
}
