using System.Text.Json;
using static Yawble.Core.Bus.BusEngine;
using static Yawble.Core.Bus.DeliverableIdleness;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// The expiry sweep: it looks at every team's open deliverables, warns the ones that wait on the person's answer a day
/// before they expire, and expires the ones nothing works whose time is up (<see cref="DeliverableIdleness"/> is the
/// arithmetic). Its own state is when the next sweep is due and who is told of a warning.
///
/// Called with the bus gate held, by the engine's pump pass and by its SweepExpiryAsync: it reads and writes through
/// the bus store, and each warning and expiry is a message it publishes through the engine. It never takes the gate
/// and calls nothing of the engine but what it is given. A debug build asserts that the gate is taken.
/// </summary>
internal sealed class DeliverableExpirySweep
{
    private readonly BusStore _store;
    private readonly Func<NewMessage, Message> _publish;
    private readonly Func<IEnumerable<RunContext>> _liveRuns;
    private readonly Action<string> _log;
    private readonly Func<bool> _gateHeld;
    private readonly Func<long, string, int>? _stopRuns;

    /// <param name="store">The bus store.</param>
    /// <param name="publish">Appends a message to the log and wakes the pump (the engine's Publish).</param>
    /// <param name="liveRuns">The active runs as they are now.</param>
    /// <param name="log">The bus log.</param>
    /// <param name="gateHeld">Whether the bus gate is taken now.</param>
    /// <param name="stopRuns">Stops the runs working a deliverable (its id) with a reason: the number stopped. Null stops none.</param>
    public DeliverableExpirySweep(BusStore store, Func<NewMessage, Message> publish, Func<IEnumerable<RunContext>> liveRuns, Action<string> log, Func<bool> gateHeld,
        Func<long, string, int>? stopRuns = null)
    {
        _store = store;
        _publish = publish;
        _liveRuns = liveRuns;
        _log = log;
        _gateHeld = gateHeld;
        _stopRuns = stopRuns;
    }

    private IEnumerable<RunContext> LiveRuns => _liveRuns();

    private Message Publish(NewMessage message) => _publish(message);

    private void Log(string line) => _log(line);

    private int ExpiryDaysOf(long teamId) => DeliverableIdleness.ExpiryDaysOf(_store, teamId);

    [System.Diagnostics.Conditional("DEBUG")]
    private void AssertGateHeld() => System.Diagnostics.Debug.Assert(_gateHeld(), "the expiry sweep runs with the bus gate held");

    /// <summary>
    /// Called (under the gate: it must not call back into the bus) once per warning, after it is recorded: the core posts
    /// it as a Concierge Update.
    /// </summary>
    public Action<DeliverableExpiryWarning>? ExpiryWarned { get; set; }

    /// <summary>Called (under the gate) with the team and the deliverable right after the app expired it: the engine looks back on it.</summary>
    public Action<long, long>? Expired { get; set; }

    private DateTimeOffset _nextExpirySweep = DateTimeOffset.MinValue;

    /// <summary>Called by the pump pass (under the gate), at most every <see cref="ExpirySweepInterval"/>.</summary>
    internal void SweepExpiryIfDue()
    {
        AssertGateHeld();
        var wall = DateTimeOffset.UtcNow;
        if (wall < _nextExpirySweep) return;
        _nextExpirySweep = wall + ExpirySweepInterval;
        try { SweepExpiry(_store.Clock.GetUtcNow()); }
        catch (Exception ex)
        {
            Logs.Diag.Warning("bus", $"deliverable expiry sweep failed: {ex.GetType().Name}: {ex.Message}",
                ("check", "deliverable expiry sweep"), ("exception", ex.GetType().Name));
        }
    }

    /// <summary>Warns and expires as of <paramref name="now"/>. The number expired.</summary>
    internal int SweepExpiry(DateTimeOffset now)
    {
        AssertGateHeld();
        var expired = 0;
        var pending = _store.Pending();
        foreach (var team in _store.Teams())
        {
            var days = ExpiryDaysOf(team.Id);
            // Nothing can be due in a deliverable whose newest message is newer than this: a warning comes at N-1 days of
            // quiet, and an expiry no sooner than a day after the warning (whose own message is the newest then).
            var quiet = TimeSpan.FromDays(Math.Min(days - 1, 1));
            foreach (var w in _store.DeliverablesOf(team.Name, -1))
            {
                if (now - w.Last < quiet) continue;
                if (_store.DeliverableEnded(w.Id)) continue;
                var thread = _store.Deliverable(w.Id);
                if (IdleOf(team.Id, w.Id, thread, pending, now) is not { } idle) continue;
                if (idle is { Question: { } q, Warned: false, WarnAt: { } warnAt } && now >= warnAt) Warn(team.Id, team.Name, w.Id, thread, idle, q, now);
                else if (now >= idle.ExpiresAt)
                {
                    Expire(team.Name, w.Id, thread, idle, now);
                    try { Expired?.Invoke(team.Id, w.Id); }
                    catch (Exception ex) { _log($"deliverable {w.Id}: its retrospective after the expiry failed: {ex.Message}"); }
                    expired++;
                }
            }
        }
        return expired;
    }

    private void Warn(long teamId, string team, long correlation, IReadOnlyList<Message> thread, IdleDeliverable idle, Message question, DateTimeOffset now)
    {
        var expiresAt = Max(idle.IdleSince + TimeSpan.FromDays(idle.Days), now + ExpiryNotice);
        var text = WarningText(correlation, question.Seq);
        _store.InTransaction(() =>
        {
            _store.SetDeliverableWarned(correlation, idle.IdleSince, now, question.Seq);
            Publish(new NewMessage(DeliverableExpiring,
                JsonSerializer.Serialize(new { team, text, question = question.Seq, expiresAt = Iso(expiresAt) }),
                MessageTypes.HostSource, thread[^1].Seq));
        });
        Log($"deliverable {correlation} of {team}: warned that it expires at {Iso(expiresAt)} (waits on question {question.Seq})");
        try { ExpiryWarned?.Invoke(new DeliverableExpiryWarning(teamId, team, correlation, question.Seq, expiresAt, text)); }
        catch (Exception ex) { Log($"deliverable {correlation}: posting the expiry warning failed: {ex.Message}"); }
    }

    private void Expire(string team, long correlation, IReadOnlyList<Message> thread, IdleDeliverable idle, DateTimeOffset now)
    {
        // Like a close: its queued work is dropped and its runs are stopped, and nothing queued before the end starts
        // (the engine's admission). An idle deliverable normally has neither; the counts say so.
        var stopped = 0;
        _store.InTransaction(() =>
        {
            var cancelled = _store.CancelWakes(correlation);
            var dropped = _store.DropQueuedWorkOf(correlation);
            Publish(new NewMessage(MessageTypes.DeliverableExpired,
                JsonSerializer.Serialize(new
                {
                    team, reason = "expired", detail = $"no activity for {idle.Days} day{(idle.Days == 1 ? "" : "s")}",
                    // The recorded end is the last real activity, not the expiry: expiry adds no time to the deliverable.
                    endedAt = Iso(idle.LastActivity), expiredAt = Iso(now), expiryDays = idle.Days,
                    question = idle.Question?.Seq, wakesCancelled = cancelled,
                    queuedDropped = dropped, runsStopped = stopped = _stopRuns is null ? 0 : LiveRuns.Count(r => r.Correlation == correlation),
                }),
                MessageTypes.HostSource, thread[^1].Seq));
        });
        // Each run is cancelled once the end is recorded: its tool calls are refused from now on.
        if (stopped > 0) _stopRuns?.Invoke(correlation, ExpiredReason);
        Log($"deliverable {correlation} of {team}: expired (no activity since {Iso(idle.IdleSince)}); {stopped} run(s) stopped");
    }

    /// <summary>
    /// The deliverable's idle state as of <paramref name="now"/>, or null when it is not idle: a run of it is active, a
    /// delivery in it is pending (queued or running), a wake is set in it, or an automatic resume is due in it.
    /// </summary>
    private IdleDeliverable? IdleOf(long teamId, long correlation, IReadOnlyList<Message> thread, IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now) =>
        DeliverableIdleness.IdleOf(_store, LiveRuns, teamId, correlation, thread, pending, now);
}
