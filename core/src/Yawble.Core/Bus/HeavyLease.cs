using System.Collections.Concurrent;
using System.Globalization;
using static Yawble.Core.Bus.LeaseReads;

namespace Yawble.Core.Bus;

/// <summary>One holder of the heavy-work lease, or one run waiting for it (Since: when it took it, or when it queued).</summary>
public sealed record LeaseEntry(string Team, string Member, string What, string Since, int? Position = null);

/// <summary>
/// What a script run's asking for the lease gave: <paramref name="Held"/> when it holds it now, else its
/// <paramref name="Position"/> in the queue; <paramref name="Turn"/> completes when the lease is its own (it is cancelled
/// when the run gives up its place first).
/// </summary>
public sealed record ScriptLeaseTicket(bool Held, int? Position, Task Turn);

/// <summary>The heavy-work lease as the Monitor, the member cards and system_status show it.</summary>
public sealed record LeaseSnapshot(int Limit, IReadOnlyList<LeaseEntry> Holders, IReadOnlyList<LeaseEntry> Queue);

/// <summary>
/// The heavy-work lease: agents on one computer share its CPU and memory, so a full build, a
/// whole test suite or an image build should run a few at a time (app.heavyWorkAtOnce, default 1). A member takes the
/// lease before such a step and gives it back after.
///
/// - Busy: the caller joins an ordered queue, one entry per run (asking again keeps its place). acquire is answered at
///   once with its position; wait blocks (without the gate) until the run holds the lease or <see cref="WaitLimit"/>
///   passes, and the run calls it again while queued.
/// - The lease passes to the first queued run when a holder releases, when a holder's run ends, or when a holder has had
///   it for <see cref="LeaseLimit"/>. A queued run that ends leaves the queue (and so does one that calls release).
/// - The new holder is told in its run: a lease wait going returns with it, else the reply to its next bus tool call
///   (any tool) starts with the notice, and lease status / acquire say so. A run cannot be given a bus message mid-run (deliveries start the member's NEXT
///   run), and the lease belongs to the run, so a delivery would arrive after the lease was already gone.
/// - While a run waits in the queue its idle watchdog is held (<see cref="RunContext.IdleClock"/>): waiting for the
///   lease is not being stuck. It gets a full idle window back when it is given the lease or leaves the queue.
/// - A script run takes the same lease around its heavy work (<see cref="ScriptLeaseAcquire"/>): it holds one of
///   the same places and waits in the same queue, in order with the agents' runs. It is not told by a notice: its
///   call waits until the lease is its own. It gives the lease back when its heavy work ends or its run does.
/// The state lives in memory: runs do not survive a restart either.
/// How long a holder has had the lease is measured in elapsed time (the clock's timestamps), so setting the computer's clock
/// neither lapses a lease nor makes it last. The times people read (since, the history) are clock times.
///
/// The lease owns its holders, its queue, its notices, its history and its reading of app.heavyWorkAtOnce; nothing else
/// changes them. Of the engine it asks one thing: whether an agent's run is still active.
///
/// Called with the bus gate held: every member but <see cref="TakeLeaseNotice"/> and <see cref="HeavySettingChanged"/>
/// (each one write the gate's holder tolerates) reads or changes the lists, and the gate is what orders a lease call
/// with a run's end and a pump pass. It never takes the gate. A debug build asserts that the gate is taken where the
/// lease changes hands.
/// </summary>
internal sealed class HeavyLease
{
    private readonly TimeProvider _clock;
    private readonly Func<int> _heavyWorkAtOnce;
    private readonly Func<long, bool> _runIsActive;
    private readonly Func<long, MemberRef, RunContext> _scriptRun;
    private readonly Func<bool> _gateHeld;

    /// <param name="clock">The bus clock.</param>
    /// <param name="heavyWorkAtOnce">app.heavyWorkAtOnce as it is saved now.</param>
    /// <param name="runIsActive">Whether the agent's run of this id is active now.</param>
    /// <param name="scriptRun">Makes the run a script's lease is held as, from its lease key and its member.</param>
    /// <param name="gateHeld">Whether the bus gate is taken now.</param>
    public HeavyLease(TimeProvider clock, Func<int> heavyWorkAtOnce, Func<long, bool> runIsActive, Func<long, MemberRef, RunContext> scriptRun, Func<bool> gateHeld)
    {
        _clock = clock;
        _heavyWorkAtOnce = heavyWorkAtOnce;
        _runIsActive = runIsActive;
        _scriptRun = scriptRun;
        _gateHeld = gateHeld;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void AssertGateHeld() => System.Diagnostics.Debug.Assert(_gateHeld(), "the heavy-work lease is called with the bus gate held");

    /// <summary>
    /// The holders, the queue and the history as they are, and app.heavyWorkAtOnce as the lease last read it (0 before
    /// its first reading): what the engine copies into the view it publishes. Under the gate.
    /// </summary>
    internal IReadOnlyList<LeaseHold> Holders => _leaseHolders;
    internal IReadOnlyList<LeaseHold> Queue => _leaseQueue;
    internal IReadOnlyList<LeaseUse> History => _leaseHistory;
    internal int HeavyAtOnceRead => _heavyAtOnce;

    internal const int LeaseHistoryMax = 2000;
    private readonly List<LeaseUse> _leaseHistory = [];

    private LeaseUse NewLeaseUse(RunContext run, string what, DateTimeOffset now)
    {
        var use = new LeaseUse(run.RunId, run.Deliverable, run.Member.Name, what, now);
        if (IsScriptLease(run.RunId)) return use; // a script run is in no deliverable: its uses are not a deliverable's history
        _leaseHistory.Add(use);
        if (_leaseHistory.Count > LeaseHistoryMax) _leaseHistory.RemoveRange(0, _leaseHistory.Count - LeaseHistoryMax);
        return use;
    }

    /// <summary>The lease's uses in one deliverable (under the gate).</summary>
    internal IReadOnlyList<Teams.DigestLease> LeaseUsesOf(long deliverable) =>
        [.. _leaseHistory.Where(u => u.Deliverable == deliverable).Select(u => new Teams.DigestLease(u.Member, u.What, u.AskedAt, u.GrantedAt, u.EndedAt))];

    /// <summary>
    /// A run's waits in the lease's queue as of <paramref name="now"/> (under the gate), from asking to
    /// being given it, leaving the queue or the run's end; one still waiting runs to now. A lease given at once is no wait.
    /// The lease itself is the record, so every run has them, whatever its idle clock keeps.
    /// </summary>
    private List<ActivitySpan> LeaseWaitsOf(long runId, DateTimeOffset now) =>
        LeaseWaitSpans(_leaseHistory.Where(u => u.RunId == runId).Select(u => new LeaseWait(u.AskedAt, u.GrantedAt ?? u.EndedAt)), now);

    /// <summary>
    /// A run's stalls and lease waits for the board's time: what its idle clock keeps, with its waits in the lease's
    /// queue (<see cref="LeaseWaitsOf"/>) added to the holds and overlapping holds joined into one.
    /// </summary>
    internal RunActivitySpans ActivityOf(RunContext run, DateTimeOffset now) => LeaseReads.ActivityOf(run, LeaseWaitsOf(run.RunId, now), now);

    private readonly List<LeaseHold> _leaseHolders = [];
    private readonly List<LeaseHold> _leaseQueue = [];

    /// <summary>What a run must be told on its next tool call (it was given the lease, or lost it to the time limit).</summary>
    private readonly ConcurrentDictionary<long, string> _leaseNotices = new();

    /// <summary>The longest a lease is honoured without being given back; then the next in line gets it.</summary>
    public static readonly TimeSpan LeaseLimit = TimeSpan.FromMinutes(30);

    /// <summary>The range of app.heavyWorkAtOnce.</summary>
    public const int MaxHeavyAtOnce = 16;

    /// <summary>Called (under the gate) when the holders or the queue changed: the core turns it into a "lease.changed" event.</summary>
    public Action? LeaseChanged { get; set; }

    public const string LeaseChangedEvent = "lease.changed";

    // app.heavyWorkAtOnce, cached: read again after a policy save (Reschedule marks it stale) or after a minute at most,
    // never on every pump pass, poll or lease call.
    private int _heavyAtOnce;
    private long _heavyReadAt = long.MinValue;
    private static readonly long HeavyCacheMs = 60_000;

    private int HeavyAtOnce
    {
        get
        {
            var tick = Environment.TickCount64;
            if (_heavyReadAt == long.MinValue || tick - _heavyReadAt >= HeavyCacheMs)
            {
                _heavyAtOnce = Math.Clamp(_heavyWorkAtOnce(), 1, MaxHeavyAtOnce);
                _heavyReadAt = tick;
            }
            return _heavyAtOnce;
        }
    }

    /// <summary>The policy changed: read app.heavyWorkAtOnce again at the next lease pass. Called without the gate.</summary>
    internal void HeavySettingChanged() => _heavyReadAt = long.MinValue;

    /// <summary>The longest step name kept (agent-facing text and the UI).</summary>
    public const int MaxWhatLength = 80;

    /// <summary>A step's name on one line: trimmed, runs of whitespace (newlines too) as one space, at most 80 characters.</summary>
    internal static string NormalizeWhat(string? what)
    {
        var one = string.Join(' ', (what ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (one.Length == 0) return "a heavy step";
        return one.Length <= MaxWhatLength ? one : one[..(MaxWhatLength - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// A run's lease call: acquire (at once when a place is free and nobody waits, else a place in the queue), release, or
    /// status. The answer is what the run's agent reads. The run is active.
    /// </summary>
    internal string Lease(RunContext run, string action, string? what)
    {
        AssertGateHeld();
        var now = _clock.GetUtcNow();
        TidyLease(now);
        switch (action)
        {
            case "acquire":
            {
                // Whatever the run was about to be told (a lapsed lease) is out of date: this answer is the news.
                _leaseNotices.TryRemove(run.RunId, out _);
                var (hold, place) = Join(run, what, now);
                return hold is not null ? Granted(hold) : QueuedText(run, place);
            }
            case "release":
            {
                foreach (var gone in _leaseHolders.Concat(_leaseQueue).Where(h => h.Run.RunId == run.RunId)) gone.Use.EndedAt ??= now;
                var held = _leaseHolders.RemoveAll(h => h.Run.RunId == run.RunId);
                var queued = _leaseQueue.RemoveAll(q => q.Run.RunId == run.RunId);
                EndWait(run.RunId, ended: false); // a wait of the same run still going answers now: it has no place to wait in
                _leaseNotices.TryRemove(run.RunId, out _);
                if (queued > 0) run.IdleClock?.Resume();
                if (queued > 0) run.RunTime?.QueueLeft();
                if (held + queued > 0)
                {
                    Logs.Diag.Debug("lease", $"lease: {run.Member.Qualified} {(held > 0 ? "released it" : "left the queue")}",
                        ("team", run.Member.Team), ("member", run.Member.Qualified), ("run", run.RunId));
                    TidyLease(now);
                    LeaseChanged?.Invoke();
                }
                return queued > 0 ? "ok: you left the queue." : "ok: released.";
            }
            case "status":
            {
                // A pending notice is said once, here or on the next tool call, never both.
                var pending = _leaseNotices.TryRemove(run.RunId, out var n) ? n : null;
                if (_leaseHolders.FirstOrDefault(h => h.Run.RunId == run.RunId) is { } mine) return Granted(mine);
                return pending is null ? LeaseStatusText(run.RunId) : $"{pending} Now: {LeaseStatusText(run.RunId)}";
            }
            default:
                throw new BusRefusal("bad_params", "action is acquire, wait, release or status");
        }
    }

    /// <summary>
    /// The run holds the lease (the hold it has, or one taken now when a place is free and nobody waits), else its place
    /// in the queue from 0 (joined at the end when it had none; asking again keeps the place and the first step).
    /// </summary>
    private (LeaseHold? Hold, int Place) Join(RunContext run, string? what, DateTimeOffset now)
    {
        if (_leaseHolders.FirstOrDefault(h => h.Run.RunId == run.RunId) is { } mine) return (mine, -1);
        var place = _leaseQueue.FindIndex(q => q.Run.RunId == run.RunId);
        if (place >= 0) return (null, place);
        var step = NormalizeWhat(what);
        if (_leaseQueue.Count == 0 && _leaseHolders.Count < HeavyAtOnce)
        {
            var hold = new LeaseHold(run, step, now, _clock.GetTimestamp(), NewLeaseUse(run, step, now));
            hold.Use.GrantedAt = now;
            _leaseHolders.Add(hold);
            Logs.Diag.Debug("lease", $"lease: {run.Member.Qualified} holds it for \"{step}\"",
                ("team", run.Member.Team), ("member", run.Member.Qualified), ("run", run.RunId), ("step", step));
            LeaseChanged?.Invoke();
            return (hold, -1);
        }
        _leaseQueue.Add(new LeaseHold(run, step, now, _clock.GetTimestamp(), NewLeaseUse(run, step, now)));
        place = _leaseQueue.Count - 1;
        run.IdleClock?.Hold();
        run.RunTime?.QueueJoined();
        Logs.Diag.Debug("lease", $"lease: {run.Member.Qualified} queued for \"{step}\" at position {place + 1}",
            ("team", run.Member.Team), ("member", run.Member.Qualified), ("run", run.RunId), ("step", step));
        LeaseChanged?.Invoke();
        return (null, place);
    }

    /// <summary>Time left at which a lease answer warns the run (work time, or time to the upper bound).</summary>
    internal static readonly TimeSpan LittleTimeLeft = TimeSpan.FromMinutes(15);

    private const string HandBackAdvice = "Hand back what you have now, naming the step not run, unless the step fits in the time left.";

    /// <summary>
    /// The warning for a run with little time left, or null (a run with no run time too). While the run is queued only the
    /// upper bound runs down, so only it is named; holding the lease, the shorter of the work time and the bound is.
    /// Read under the gate.
    /// </summary>
    private static string? LittleTimeNote(RunContext run, bool queued)
    {
        if (run.RunTime?.Read() is not { } time) return null;
        var bound = time.BoundLeft;
        if (queued)
            return bound > LittleTimeLeft ? null
                : $"Only {Launch.RunTimeTexts.Length(bound)} are left before this run reaches its upper bound, and waiting uses them up.";
        var work = time.WorkLeft;
        if (Math.Min(work.Ticks, bound.Ticks) > LittleTimeLeft.Ticks) return null;
        return work <= bound
            ? $"Only {Launch.RunTimeTexts.Length(work)} of work time are left; the run ends then."
            : $"Only {Launch.RunTimeTexts.Length(bound)} are left before this run reaches its upper bound; the run ends then.";
    }

    private static string GrantNotice(RunContext run, string what) =>
        $"You now hold the heavy-work lease for \"{what}\"; run it, then release." +
        (LittleTimeNote(run, queued: false) is { } note ? $" {note} {HandBackAdvice}" : "");

    private string QueuedText(RunContext run, int place) =>
        LittleTimeNote(run, queued: true) is { } note
            ? $"queued, position {place + 1}; {HoldersText()}. {note} {HandBackAdvice} If it fits, call lease with action wait."
            : $"queued, position {place + 1}; {HoldersText()}. Call lease with action wait (repeat it until you hold the lease); " +
              "do not end your turn or start a timer.";

    // ------------------------------------------------------------------ an agent run's wait

    /// <summary>
    /// The longest one lease wait blocks: under every agent CLI's tool-call timeout, so the call returns and the agent
    /// calls wait again.
    /// </summary>
    public static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(4.5);

    /// <summary>
    /// The start of a run's lease wait: <paramref name="Answer"/> when it is answered at once (the run holds the lease),
    /// else the <paramref name="Turn"/> to wait for, which completes when the lease is the run's own or the wait has
    /// nothing left to wait for, and is cancelled when the run ends.
    /// </summary>
    internal sealed record LeaseWaitStart(string? Answer, Task? Turn);

    /// <summary>
    /// A run's lease wait begins (under the gate): it joins as acquire does, and is answered at once when it holds the
    /// lease; else it gets its turn, the same one a script run waits for, and the engine waits for it without the gate,
    /// then answers with <see cref="WaitAnswer"/>. While the turn is out, the run's being given the lease completes it
    /// instead of leaving a notice: the wait's answer is the news, said once.
    /// </summary>
    internal LeaseWaitStart WaitBegin(RunContext run, string? what)
    {
        AssertGateHeld();
        var now = _clock.GetUtcNow();
        TidyLease(now);
        _leaseNotices.TryRemove(run.RunId, out _);
        var (hold, _) = Join(run, what, now);
        if (hold is not null) return new LeaseWaitStart(Granted(hold), null);
        if (!_turns.TryGetValue(run.RunId, out var turn))
            _turns[run.RunId] = turn = new LeaseTurn(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
        return new LeaseWaitStart(null, turn.Turn.Task);
    }

    /// <summary>
    /// A run's lease wait ends (under the gate), its turn given up: the answer when it returns (held, or still queued
    /// at its kept position). A wait cut off (<paramref name="cutOff"/>: its call was cancelled) answers nothing, and a
    /// lease it was given meanwhile is told on the run's next tool call as usual.
    /// </summary>
    internal string WaitAnswer(RunContext run, bool cutOff)
    {
        AssertGateHeld();
        TidyLease(_clock.GetUtcNow());
        var hadTurn = _turns.Remove(run.RunId, out var turn);
        var mine = _leaseHolders.FirstOrDefault(h => h.Run.RunId == run.RunId);
        if (cutOff)
        {
            // Given the lease while the call was going, with nobody to read the answer: the notice says it.
            if (mine is not null && hadTurn && turn!.Turn.Task.IsCompletedSuccessfully)
                _leaseNotices[run.RunId] = GrantNotice(run, mine.What);
            return "";
        }
        _leaseNotices.TryRemove(run.RunId, out _);
        if (mine is not null) return Granted(mine);
        var place = _leaseQueue.FindIndex(q => q.Run.RunId == run.RunId);
        return place >= 0
            ? (LittleTimeNote(run, queued: true) is { } note
                ? $"still queued, position {place + 1}; {HoldersText()}. {note} {HandBackAdvice} If it fits, call lease with action wait again."
                : $"still queued, position {place + 1}; {HoldersText()}. Call lease with action wait again; do not end your turn or start a timer.")
            : $"you are not in the queue: {LeaseStatusText(run.RunId)}";
    }

    /// <summary>
    /// An agent run's wait still going ends: <paramref name="ended"/> (its run ended) cancels it, else it is answered
    /// now. A script run's turn is not touched here.
    /// </summary>
    private void EndWait(long runId, bool ended)
    {
        if (IsScriptLease(runId) || !_turns.Remove(runId, out var turn)) return;
        if (ended) turn.Turn.TrySetCanceled();
        else turn.Turn.TrySetResult();
    }

    private static string Granted(LeaseHold hold) =>
        $"ok: you hold the heavy-work lease for \"{hold.What}\" (since {hold.Since.UtcDateTime:HH:mm} UTC, at most {LeaseLimit.TotalMinutes:0} minutes). " +
        "Run it, then call lease with action release as soon as it finishes." +
        (LittleTimeNote(hold.Run, queued: false) is { } note ? $" {note} {HandBackAdvice}" : "");

    /// <summary>
    /// Drops holders whose run ended or whose time is up, and queue entries whose run ended, then gives free places to
    /// the queue in order. Called under the gate: by every lease call, at a run's end, and by every pump pass.
    /// <paramref name="now"/> is the clock time the changes are recorded at; a holder's time is measured from its timestamp.
    /// </summary>
    internal void TidyLease(DateTimeOffset now)
    {
        AssertGateHeld();
        foreach (var gone in _leaseQueue.Where(q => !LeaseRunGoes(q.Run.RunId)))
        {
            gone.Use.EndedAt ??= now;
            gone.Run.RunTime?.QueueLeft();
            EndWait(gone.Run.RunId, ended: true); // its run's wait, if one is going, ends with it
        }
        var changed = _leaseQueue.RemoveAll(q => !LeaseRunGoes(q.Run.RunId)) > 0;
        foreach (var h in _leaseHolders.ToArray())
        {
            var ended = !LeaseRunGoes(h.Run.RunId);
            if (!ended && _clock.GetElapsedTime(h.SinceStamp) <= LeaseLimit) continue;
            _leaseHolders.Remove(h);
            h.Use.EndedAt ??= now;
            changed = true;
            if (!ended)
            {
                var after = _leaseQueue.Count > 0 ? "and went to the next in line" : "and was released";
                if (IsScriptLease(h.Run.RunId) && _turns.Remove(h.Run.RunId, out var lapsed))
                    lapsed.Lapsed?.Invoke($"the heavy-work lease for \"{h.What}\" passed its {LeaseLimit.TotalMinutes:0}-minute limit {after}");
                else
                    _leaseNotices[h.Run.RunId] = $"Your heavy-work lease for \"{h.What}\" passed its {LeaseLimit.TotalMinutes:0}-minute limit {after}. " +
                                             "Take it again with lease acquire before any more heavy work.";
                // Not routine: a holder that kept the lease past its limit is said, as a warning.
                Logs.Diag.Warning("lease", $"lease: {h.Run.Member.Qualified} passed the {LeaseLimit.TotalMinutes:0}-minute limit",
                    ("team", h.Run.Member.Team), ("member", h.Run.Member.Qualified), ("run", h.Run.RunId), ("step", h.What));
            }
        }
        var limit = HeavyAtOnce;
        while (_leaseHolders.Count < limit && _leaseQueue.Count > 0)
        {
            var next = _leaseQueue[0];
            _leaseQueue.RemoveAt(0);
            _leaseHolders.Add(next with { Since = now, SinceStamp = _clock.GetTimestamp() });
            next.Use.GrantedAt = now;
            next.Run.IdleClock?.Resume(); // a full idle window from now
            next.Run.RunTime?.QueueLeft();
            // A script run's call, or an agent run's lease wait, waits for its turn; an agent's run that is not waiting
            // is told on its next tool call.
            if (_turns.TryGetValue(next.Run.RunId, out var turn)) turn.Turn.TrySetResult();
            else _leaseNotices[next.Run.RunId] = GrantNotice(next.Run, next.What);
            Logs.Diag.Debug("lease", $"lease: handed to {next.Run.Member.Qualified} for \"{next.What}\"",
                ("team", next.Run.Member.Team), ("member", next.Run.Member.Qualified), ("run", next.Run.RunId), ("step", next.What));
            changed = true;
        }
        if (changed) LeaseChanged?.Invoke();
    }

    // ------------------------------------------------------------------ a script run's lease

    /// <summary>
    /// A run whose call waits for the lease: completed when the lease is its own. A script run's is kept while it holds
    /// the lease or waits (and is told by <paramref name="Lapsed"/> when it lapsed); an agent run's only while its lease
    /// wait goes (no Lapsed: a lapse is a notice).
    /// </summary>
    private sealed record LeaseTurn(TaskCompletionSource Turn, Action<string>? Lapsed);

    /// <summary>
    /// The turns: the script runs in the lease's holders or queue, by their lease key (<see cref="ScriptLeaseKey"/>),
    /// and the agent runs waiting in a lease wait, by their run id.
    /// </summary>
    private readonly Dictionary<long, LeaseTurn> _turns = [];

    /// <summary>
    /// A script run's key among the lease's runs: the negative of its script run id, so it is never an agent run's id
    /// (those count up from 1).
    /// </summary>
    private static long ScriptLeaseKey(long scriptRunId) => -scriptRunId;

    private static bool IsScriptLease(long key) => key < 0;

    /// <summary>Whether a holder's or a waiter's run still goes: an agent's run is active, a script run has not given the lease back.</summary>
    private bool LeaseRunGoes(long key) => IsScriptLease(key) ? _turns.ContainsKey(key) : _runIsActive(key);

    /// <summary>
    /// A script run takes the heavy-work lease, as an agent's run does with lease acquire: at once when a place is free
    /// and nobody waits, else it joins the queue in order. The answer says whether it holds the lease now, its position
    /// when it waits, and <see cref="ScriptLeaseTicket.Turn"/>, which completes when the lease is its own. A run that
    /// already holds or waits keeps its place. The lease is given back with <see cref="ScriptLeaseRelease"/>; a holder
    /// that keeps it past <see cref="LeaseLimit"/> loses it, and <paramref name="lapsed"/> is told why.
    /// </summary>
    internal ScriptLeaseTicket ScriptLeaseAcquire(MemberRef member, long scriptRunId, string? what, Action<string>? lapsed)
    {
        AssertGateHeld();
        var key = ScriptLeaseKey(scriptRunId);
        var now = _clock.GetUtcNow();
        TidyLease(now);
        if (_turns.TryGetValue(key, out var mine))
        {
            var at = _leaseQueue.FindIndex(q => q.Run.RunId == key);
            return new ScriptLeaseTicket(at < 0, at < 0 ? null : at + 1, mine.Turn.Task);
        }
        var step = NormalizeWhat(what);
        var run = _scriptRun(key, member);
        var party = new LeaseTurn(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), lapsed);
        _turns[key] = party;
        var hold = new LeaseHold(run, step, now, _clock.GetTimestamp(), NewLeaseUse(run, step, now));
        if (_leaseQueue.Count == 0 && _leaseHolders.Count < HeavyAtOnce)
        {
            hold.Use.GrantedAt = now;
            _leaseHolders.Add(hold);
            party.Turn.TrySetResult();
            Logs.Diag.Debug("lease", $"lease: the script {member.Qualified} holds it for \"{step}\"",
                ("team", member.Team), ("member", member.Qualified), ("scriptRun", scriptRunId), ("step", step));
            LeaseChanged?.Invoke();
            return new ScriptLeaseTicket(true, null, party.Turn.Task);
        }
        _leaseQueue.Add(hold);
        Logs.Diag.Debug("lease", $"lease: the script {member.Qualified} queued for \"{step}\" at position {_leaseQueue.Count}",
            ("team", member.Team), ("member", member.Qualified), ("scriptRun", scriptRunId), ("step", step));
        LeaseChanged?.Invoke();
        return new ScriptLeaseTicket(false, _leaseQueue.Count, party.Turn.Task);
    }

    /// <summary>
    /// A script run gives the lease back, or leaves the queue; the next in line gets it. Nothing happens for a run that
    /// neither holds it nor waits.
    /// </summary>
    internal void ScriptLeaseRelease(long scriptRunId)
    {
        AssertGateHeld();
        var key = ScriptLeaseKey(scriptRunId);
        if (!_turns.Remove(key, out var party)) return;
        party.Turn.TrySetCanceled(); // a call still waiting for its turn ends
        var now = _clock.GetUtcNow();
        Logs.Diag.Debug("lease", $"lease: script run {scriptRunId} {(_leaseHolders.Any(h => h.Run.RunId == key) ? "released it" : "left the queue")}", ("scriptRun", scriptRunId));
        TidyLease(now); // drops its hold or its place, and hands the place on
    }

    /// <summary>The notice a run must read on its next tool call, taken once (no gate: the gateway calls it per tool call).</summary>
    internal string? TakeLeaseNotice(long runId) => _leaseNotices.TryRemove(runId, out var notice) ? notice : null;

    private string HoldersText() =>
        _leaseHolders.Count == 0
            ? "nobody holds it"
            : string.Join("; ", _leaseHolders.Select(h => $"{h.Run.Member.Qualified} holds it for \"{h.What}\" since {h.Since.UtcDateTime:HH:mm} UTC ({(int)_clock.GetElapsedTime(h.SinceStamp).TotalMinutes} min)"));

    private string LeaseStatusText(long? self = null)
    {
        var limit = HeavyAtOnce;
        var head = _leaseHolders.Count == 0 ? $"free ({limit} at once)" : $"{HoldersText()} ({_leaseHolders.Count} of {limit} at once)";
        if (_leaseQueue.Count == 0) return head + "; nobody waiting.";
        var queue = string.Join(", ", _leaseQueue.Select((q, i) =>
            $"{i + 1}. {q.Run.Member.Qualified}{(q.Run.RunId == self ? " (you)" : "")} for \"{q.What}\" since {q.Since.UtcDateTime:HH:mm} UTC"));
        return $"{head}; waiting: {queue}.";
    }

    /// <summary>A run that ends gives back the lease it held and leaves the queue; the next in line gets it.</summary>
    internal void ReleaseLeaseOf(long runId)
    {
        AssertGateHeld();
        _leaseNotices.TryRemove(runId, out _);
        EndWait(runId, ended: true);
        if (_leaseHolders.Any(h => h.Run.RunId == runId) || _leaseQueue.Any(q => q.Run.RunId == runId)) TidyLease(_clock.GetUtcNow());
    }

    /// <summary>One line for system_status: "free" or who holds it and how many wait.</summary>
    internal string LeaseStatusTextNow()
    {
        AssertGateHeld();
        TidyLease(_clock.GetUtcNow());
        return LeaseStatusText();
    }

    /// <summary>"holding" / "waiting" for a member's card (null: neither), with what for and the queue position.</summary>
    internal (string State, string What, int? Position)? LeaseOf(long memberId) => LeaseReads.LeaseOf(memberId, _leaseHolders, _leaseQueue);
}
