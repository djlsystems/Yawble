using System.Text.Json;
using System.Text.Json.Nodes;
using static Yawble.Core.Bus.DeliverableStallRules;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// The stall watcher: it looks at every team's open deliverables, at every run end and at most once a minute otherwise,
/// for one at a dead end (nothing running, queued or asked, nothing due, nothing waiting on the person). One that stays
/// there for the grace period gets a nudge for its Manager in its thread; after <see cref="DeliverableStallRules.MaxNudges"/>
/// nudges in <see cref="DeliverableStallRules.NudgeWindow"/>, or when the Manager's run after a nudge leaves the same dead
/// end, it is raised to the person once (a message in its thread and a Needs you entry), and nothing more is done for it
/// until something moves. <see cref="DeliverableStallRules"/> is the decision; this class gathers the reads, keeps when
/// each stall was first seen, and acts.
///
/// Called with the bus gate held, by the engine's pump pass and by its CheckStallsAsync. It never takes the gate and
/// calls nothing of the engine but what it is given. A debug build asserts that the gate is taken.
/// </summary>
internal sealed partial class DeliverableStallWatch
{
    private readonly BusStore _store;
    private readonly Func<NewMessage, Message> _publish;
    private readonly Func<long, StallFacts> _teamFacts;
    private readonly Action<string> _log;
    private readonly Func<bool> _gateHeld;
    private readonly int _depthLimit;

    /// <param name="store">The bus store.</param>
    /// <param name="publish">Appends a message to the log and wakes the pump (the engine's Publish).</param>
    /// <param name="teamFacts">
    /// What keeps a team in motion now (running, queued, asks, host runs, scripts, paused, slots); the per-deliverable
    /// facts (waits on the person, a wake due, a resume due) are read here from the thread and the store.
    /// </param>
    /// <param name="log">The bus log (the app log).</param>
    /// <param name="gateHeld">Whether the bus gate is taken now.</param>
    /// <param name="depthLimit">The causation depth limit (0: none): a deliverable at it cannot take a nudge, so it is raised.</param>
    public DeliverableStallWatch(BusStore store, Func<NewMessage, Message> publish, Func<long, StallFacts> teamFacts, Action<string> log,
        Func<bool> gateHeld, int depthLimit)
    {
        _store = store;
        _publish = publish;
        _teamFacts = teamFacts;
        _log = log;
        _gateHeld = gateHeld;
        _depthLimit = depthLimit;
    }

    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>Called (under the gate: it must not call back into the bus) once per raise, after it is recorded.</summary>
    public Action<StallRaise>? Raised { get; set; }

    /// <summary>The grace period in force (the kept setting, or the default 5 minutes).</summary>
    public TimeSpan Grace => GraceOf(_store);

    internal static TimeSpan GraceOf(BusStore store) =>
        store.StallGraceMinutes() is { } m and >= MinGraceMinutes and <= MaxGraceMinutes ? TimeSpan.FromMinutes(m) : DefaultGrace;

    /// <summary>The open stalls by deliverable. Lost with the process: a restart starts each grace period again.</summary>
    private readonly Dictionary<long, StallClock> _clocks = [];

    /// <summary>The raises standing now (nothing moved since), by deliverable: the Needs you entries.</summary>
    private readonly Dictionary<long, StallRaise> _raised = [];

    /// <summary>What the time between two checks is measured on (tests set their own).</summary>
    internal TimeProvider ElapsedClock { get; set; } = TimeProvider.System;

    /// <summary>The wait for the next check; null before the first.</summary>
    private ElapsedWait? _untilNext;
    private bool _runEnded;

    [System.Diagnostics.Conditional("DEBUG")]
    private void AssertGateHeld() => System.Diagnostics.Debug.Assert(_gateHeld(), "the stall watcher runs with the bus gate held");

    /// <summary>A run ended: the next pump pass checks at once, after what the run published has been delivered.</summary>
    internal void RunEnded() => _runEnded = true;

    /// <summary>Called by the pump pass (under the gate): after a run end, or at most every <see cref="CheckInterval"/>. True when it published.</summary>
    internal bool CheckIfDue()
    {
        AssertGateHeld();
        if (!_runEnded && _untilNext is { Over: false }) return false;
        _runEnded = false;
        _untilNext = new ElapsedWait(ElapsedClock, CheckInterval);
        try { return Check(_store.Clock.GetUtcNow()) > 0; }
        catch (Exception ex)
        {
            Logs.Diag.Warning("bus", $"stall check failed: {ex.GetType().Name}: {ex.Message}",
                ("check", "deliverable stall watch"), ("exception", ex.GetType().Name));
            return false;
        }
    }

    /// <summary>The time of day and the elapsed time at the last check; null before the first.</summary>
    private (DateTimeOffset Wall, long Stamp)? _lastLook;

    /// <summary>
    /// The computer's clock was set since the last check (the time of day moved by another amount than the time that
    /// passed): the grace periods going on move with it, so a stall is neither nudged at once nor hours late. When a stall
    /// was first seen (<see cref="StallClock.Since"/>, what people read) stays the time it was seen at.
    /// </summary>
    private void FollowClockSet()
    {
        var (wall, stamp) = (ElapsedClock.GetUtcNow(), ElapsedClock.GetTimestamp());
        var last = _lastLook;
        _lastLook = (wall, stamp);
        if (last is not { } l) return;
        var set = wall - l.Wall - ElapsedClock.GetElapsedTime(l.Stamp, stamp);
        if (set.Duration() < TimeSpan.FromSeconds(1)) return;
        foreach (var id in _clocks.Keys.ToList()) _clocks[id] = _clocks[id] with { GraceFrom = _clocks[id].GraceFrom + set };
    }

    /// <summary>Checks every team's open deliverables as of <paramref name="now"/>. The number of nudges and raises.</summary>
    internal int Check(DateTimeOffset now)
    {
        AssertGateHeld();
        FollowClockSet();
        var grace = Grace;
        var fired = 0;
        var open = new HashSet<long>();
        foreach (var team in _store.Teams())
        {
            var members = _store.TeamMembers(team.Id);
            if (members.Count == 0) continue;
            var manager = members.FirstOrDefault(m => m.Role == MemberRole.Manager);
            StallFacts teamFacts;
            try { teamFacts = _teamFacts(team.Id); }
            catch (Exception ex)
            {
                // Not knowing is not "nothing in motion": this team is left as it is until the next check.
                Logs.Diag.Warning("bus", $"stall check of team {team.Name}: its state could not be read: {ex.GetType().Name}: {ex.Message}",
                    ("team", team.Name), ("check", "deliverable stall watch"), ("exception", ex.GetType().Name));
                foreach (var id in _clocks.Keys.Concat(_raised.Keys)) open.Add(id);
                continue;
            }
            teamFacts = WithCursorsPastEnd(teamFacts, members, open);
            var teamMoving = !teamFacts.DeadEnd;
            foreach (var id in _store.OpenDeliverablesOf(team.Name))
            {
                open.Add(id);
                // A team in motion has no dead end: only its known stalls and raises are looked at again (to see them move).
                if (teamMoving && !_clocks.ContainsKey(id) && !_raised.ContainsKey(id)) continue;
                var thread = _store.Deliverable(id);
                if (thread.Count == 0) continue;
                // A deliverable a trigger started is left to the trigger's wake choice (as the idle offer leaves it).
                if (thread[0].Source.StartsWith(BusEngine.TriggerSourcePrefix, StringComparison.Ordinal)) continue;
                var facts = teamMoving ? teamFacts : teamFacts with
                {
                    WaitsOnPerson = WaitsOnPerson(thread),
                    // A wake counts only until its due time plus the grace period: one that has not fired by then is no motion.
                    WakeDue = _store.NextWakeIn(id) is { } due && due <= now + grace && now <= due + grace,
                    MemberWakeSet = members.Any(m => m.Role == MemberRole.Member
                        && _store.NextWakeOf(m.Id, id) is { } wake && now <= wake.DueAt + grace),
                    ResumeDue = DeliverableIdleness.ResumeDue(thread),
                };
                var decision = Decide(facts, thread, manager?.Qualified, _clocks.GetValueOrDefault(id), now, grace);
                if (decision.Clock is { } clock) _clocks[id] = clock;
                else _clocks.Remove(id);
                switch (decision.Action)
                {
                    case StallAction.Nudge when manager is not null && !AtDepthLimit(thread):
                        Nudge(team.Name, manager, id, thread, facts, decision);
                        fired++;
                        break;
                    case StallAction.Nudge:
                    case StallAction.Raise:
                        Raise(team.Id, team.Name, id, thread, facts, decision, now);
                        fired++;
                        break;
                }
                // The Needs you entry stands while the raise does: until something moves in the deliverable.
                if (StandingRaise(thread, manager?.Qualified) is { } raise)
                    _raised.TryAdd(id, MakeRaise(team.Id, team.Name, id, thread, raise.OccurredAt, now, teamFacts.CannotReceive));
                else if (decision.Action != StallAction.Raise) _raised.Remove(id);
                // What the screens show of it: read again from the thread when a nudge or raise was just added to it.
                if (_clocks.ContainsKey(id) || _raised.ContainsKey(id))
                {
                    var read = decision.Action == StallAction.None ? thread : _store.Deliverable(id);
                    var state = StateOf(id, read, manager?.Qualified, _clocks.GetValueOrDefault(id), now);
                    if (Shown(state, read, manager?.Qualified)) _shown[id] = new StallShown(team.Id, team.Name, state);
                    else _shown.Remove(id);
                }
                else _shown.Remove(id);
            }
        }
        ScanBlocked(now);
        // Ended (or gone) deliverables keep no stall.
        foreach (var id in _clocks.Keys.Where(k => !open.Contains(k)).ToList()) _clocks.Remove(id);
        foreach (var id in _raised.Keys.Where(k => !open.Contains(k)).ToList()) _raised.Remove(id);
        foreach (var id in _shown.Keys.Where(k => !_clocks.ContainsKey(k) && !_raised.ContainsKey(k)).ToList()) _shown.Remove(id);
        Snapshot();
        return fired;
    }

    /// <summary>Called (under the gate: it must not call back into the bus) once for each deliverable newly blocked on the person.</summary>
    public Action<BlockedOnPerson>? BlockedRaised { get; set; }

    private volatile IReadOnlyList<BlockedOnPerson> _blockedNow = [];

    /// <summary>Looks at every open deliverable for one blocked on the person (see <see cref="NeedsYouRules.BlockedEntry"/>) and tells of the new ones.</summary>
    /// <summary>The ids ("host:97", "tool:3", "folder:2", "ask:12") of a team's requests waiting for the person now; null: none are known.</summary>
    public Func<long, IReadOnlySet<string>>? PendingRequests { get; set; }

    /// <summary>Whether a request id is still pending for the team: an id nobody knows is gone.</summary>
    public Func<string, bool> RequestPendingFor(long teamId)
    {
        var pending = PendingRequests?.Invoke(teamId);
        return id => pending is not null && pending.Contains(id);
    }

    /// <summary>Whether a deliverable has a card In Progress on the board (set by the core; null: none is known).</summary>
    public Func<long, bool>? HasOpenCard { get; set; }

    /// <summary>Whether a card is on the Done lane (set by the core; null: none is known).</summary>
    public Func<long, bool>? CardIsDone { get; set; }

    /// <summary>Whether a deliverable has a run of its own, or an instruction queued or pending for it (set by the engine; null: none is known).</summary>
    public Func<long, bool>? DeliverableWorked { get; set; }

    /// <summary>
    /// Whether THIS deliverable is being worked on: a run of its own, a queued or pending instruction in it, or an open card.
    /// What the rest of the team does counts for nothing.
    /// </summary>
    public Func<bool> ActiveOf(long teamId, long deliverable) => () =>
        DeliverableWorked?.Invoke(deliverable) == true || HasOpenCard?.Invoke(deliverable) == true;

    /// <summary>
    /// The one rule for a deliverable blocked on the person, read live: the bell, the lane, system_status and Reply all
    /// come to this. A report already listed stays until answered, moved again or settled.
    /// </summary>
    public BlockedOnPerson? BlockedEntryOf(long teamId, string team, long deliverable, string? managerName, DateTimeOffset at) =>
        NeedsYouRules.BlockedEntry(teamId, team, deliverable, _store.Deliverable(deliverable), managerName, at, RequestPendingFor(teamId),
            ActiveOf(teamId, deliverable), _blockedNow.FirstOrDefault(b => b.Deliverable == deliverable)?.Seq, CardIsDone, CloseStateOf);

    /// <summary>Whether a deliverable a blocked report asks the person to close has ended, and its title (the live read of the store).</summary>
    private NeedsYouRules.ClosableState CloseStateOf(long deliverable) =>
        new(_store.DeliverableEnded(deliverable), MessageFields.TitleOf(_store.Find(deliverable)));

    private void ScanBlocked(DateTimeOffset at)
    {
        var before = _blockedNow.ToDictionary(b => b.Deliverable, b => b.Seq);
        var now = new List<BlockedOnPerson>();
        foreach (var team in _store.Teams())
        {
            var managerName = _store.TeamMembers(team.Id).FirstOrDefault(m => m.Role == MemberRole.Manager)?.Name;
            foreach (var id in _store.OpenDeliverablesOf(team.Name))
                if (BlockedEntryOf(team.Id, team.Name, id, managerName, at) is { } entry) now.Add(entry);
        }
        _blockedNow = [.. now.OrderBy(b => b.At)];
        foreach (var b in now.Where(b => !before.TryGetValue(b.Deliverable, out var seq) || seq != b.Seq))
        {
            try { BlockedRaised?.Invoke(b); }
            catch (Exception ex) { Log($"deliverable {b.Deliverable}: telling the screens it is blocked on the person failed: {ex.Message}"); }
        }
    }

    /// <summary>The deliverables blocked on the person at the last check, oldest first. Safe from any thread, without the gate.</summary>
    internal IReadOnlyList<BlockedOnPerson> Blocked() => _blockedNow;

    /// <summary>Drops a deliverable's blocked entry at once (the person replied), without waiting for the next check.</summary>
    internal void ForgetBlocked(long correlation) => _blockedNow = [.. _blockedNow.Where(b => b.Deliverable != correlation)];

    /// <summary>The deliverables shown as stalled (nudged or raised, still at a dead end or with the raise standing), by deliverable.</summary>
    private readonly Dictionary<long, StallShown> _shown = [];

    private volatile IReadOnlyList<StallRaise> _raisesNow = [];
    private volatile IReadOnlyDictionary<long, DateTimeOffset> _stalledNow = new Dictionary<long, DateTimeOffset>();
    private volatile IReadOnlyDictionary<long, StallShown> _shownNow = new Dictionary<long, StallShown>();

    /// <summary>Publishes the raises and stalls as they stand, for the screens' reads that do not take the gate.</summary>
    private void Snapshot()
    {
        _raisesNow = [.. _raised.Values.OrderBy(r => r.At)];
        _stalledNow = _clocks.ToDictionary(kv => kv.Key, kv => kv.Value.Since);
        _shownNow = new Dictionary<long, StallShown>(_shown);
    }

    private bool AtDepthLimit(IReadOnlyList<Message> thread) => _depthLimit > 0 && thread.Max(m => m.Depth) + 1 > _depthLimit;

    private void Nudge(string team, MemberRef manager, long correlation, IReadOnlyList<Message> thread, StallFacts facts, StallDecision decision)
    {
        Publish(new NewMessage(MessageTypes.Instruction(manager), BatchText.InstructionPayload(NudgeText(correlation), new JsonObject { [NudgeMarker] = true }),
            MessageTypes.HostSource, thread[^1].Seq));
        Fired("nudged", team, correlation, $"its Manager {manager.Qualified}", facts, decision);
    }

    private void Raise(long teamId, string team, long correlation, IReadOnlyList<Message> thread, StallFacts facts, StallDecision decision, DateTimeOffset now)
    {
        var title = RaiseTitle(team, correlation);
        var m = Publish(new NewMessage(StalledType,
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["team"] = team, ["text"] = title, ["why"] = decision.Why,
                ["stalledSince"] = decision.Clock is { } c ? Iso(c.Since) : null, [RaiseMarker] = true,
            }),
            MessageTypes.HostSource, thread[^1].Seq));
        var raise = MakeRaise(teamId, team, correlation, _store.Deliverable(correlation), m.OccurredAt, now, facts.CannotReceive);
        _raised[correlation] = raise;
        Snapshot(); // the screens told next see it
        Fired("raised to the person", team, correlation, "Needs you", facts, decision);
        try { Raised?.Invoke(raise); }
        catch (Exception ex) { Log($"deliverable {correlation}: telling the screens of the stall failed: {ex.Message}"); }
    }

    /// <summary>A raise with what the Needs you entry shows: the deliverable's title, why it stalled, when it expires.</summary>
    private StallRaise MakeRaise(long teamId, string team, long correlation, IReadOnlyList<Message> thread, DateTimeOffset at, DateTimeOffset now,
        string? cannotReceive)
    {
        // At a dead end nothing runs, is queued or is due, so the idle clock is the thread's own (plus any Extend).
        var idle = DeliverableIdleness.IdleOf(correlation, thread, [], now, [], () => 0, () => _store.DeliverableExpiry(correlation),
            () => DeliverableIdleness.ExpiryDaysOf(_store, teamId));
        return new StallRaise(teamId, team, correlation, at, RaiseTitle(team, correlation),
            thread.Count > 0 ? MessageFields.TitleOf(thread[0]) : "", NeedsYouRules.StalledWhy(thread, cannotReceive), idle?.ExpiresAt,
            thread.LastOrDefault(IsNudge)?.OccurredAt);
    }

    private void Fired(string what, string team, long correlation, string to, StallFacts facts, StallDecision decision)
    {
        var line = $"deliverable {correlation} of {team}: stalled, {what} ({to}): {decision.Why}; saw {facts.Words()}";
        Log(line);
        Logs.Diag.Info("bus", line, ("team", team), ("deliverable", correlation), ("check", "deliverable stall watch"), ("action", what));
    }

    private Message Publish(NewMessage message) => _publish(message);

    private void Log(string line) => _log(line);

    /// <summary>The stall state of one deliverable, for the screens. Under the gate.</summary>
    internal DeliverableStall StallOf(long correlation, string? manager, DateTimeOffset now) =>
        StateOf(correlation, _store.Deliverable(correlation), manager, _clocks.GetValueOrDefault(correlation), now);

    /// <summary>The raises standing at the last check (the Needs you entries), oldest first. Safe from any thread, without the gate.</summary>
    internal IReadOnlyList<StallRaise> Raises() => _raisesNow;

    /// <summary>The deliverables stalled at the last check, with when each was first seen. Safe from any thread, without the gate.</summary>
    internal IReadOnlyDictionary<long, DateTimeOffset> Stalled() => _stalledNow;

    /// <summary>The deliverables shown as stalled at the last check, by deliverable. Safe from any thread, without the gate.</summary>
    internal IReadOnlyDictionary<long, StallShown> ShownNow() => _shownNow;
}
