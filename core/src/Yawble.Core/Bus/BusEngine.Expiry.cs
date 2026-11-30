using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Yawble.Core.Bus.MessageFields;
using static Yawble.Core.Bus.DeliverableIdleness;

namespace Yawble.Core.Bus;

/// <summary>The one warning before a deliverable that waits on the person's answer expires.</summary>
/// <param name="Text">"#&lt;id&gt; will expire tomorrow; it waits on your answer to question &lt;n&gt;".</param>
public sealed record DeliverableExpiryWarning(long TeamId, string Team, long Deliverable, long Question, DateTimeOffset ExpiresAt, string Text);

/// <summary>
/// Deliverable expiry: an open deliverable with no activity for the team's deliverableExpiryDays (default 3) is closed by the
/// app as "expired", so nothing stays open forever. Activity is any message in it (an instruction, a run's report, a
/// hand-back, a status change, the person's answer) and the person's Extend. Never idle, so never expired: a run working it
/// or queued for it, a wake (wake_me) or an automatic resume due in it. One that waits on the person's answer to a question
/// is warned first: at N-1 days an Update and a Needs-you line say it will expire tomorrow, and it expires no sooner than a
/// day after that warning. The expiry is a message on the log (deliverable.expired): new activity reopens it like any end.
/// </summary>
public sealed partial class BusEngine
{
    public const int DefaultDeliverableExpiryDays = 3, MinDeliverableExpiryDays = 1, MaxDeliverableExpiryDays = 365;

    /// <summary>How often the pump looks for deliverables to warn about or expire.</summary>
    public static readonly TimeSpan ExpirySweepInterval = TimeSpan.FromMinutes(1);

    /// <summary>The least notice a deliverable waiting on the person gets between its warning and its expiry.</summary>
    public static readonly TimeSpan ExpiryNotice = TimeSpan.FromDays(1);

    /// <summary>The warning's message type: on the log for the record and so open views refresh; not activity.</summary>
    public const string DeliverableExpiring = "deliverable.expiring";

    /// <summary>
    /// Called (under the gate: it must not call back into the bus) once per warning, after it is recorded: the core posts
    /// it as a Concierge Update.
    /// </summary>
    public Action<DeliverableExpiryWarning>? ExpiryWarned { get; set; }

    private DateTimeOffset _nextExpirySweep = DateTimeOffset.MinValue;

    /// <summary>The team's deliverableExpiryDays, within 1-365.</summary>
    private int ExpiryDaysOf(long teamId) => DeliverableIdleness.ExpiryDaysOf(_store, teamId);

    /// <summary>The team's deliverableExpiryDays now in force (the default 3 when never set).</summary>
    public Task<int> DeliverableExpiryDaysAsync(string team, CancellationToken ct = default) =>
        WithGate(() => ExpiryDaysOf(TeamId(team)), ct);

    /// <summary>Sets the team's deliverableExpiryDays (1-365); null goes back to the default. Returns the value now in force.</summary>
    public Task<int> SetDeliverableExpiryDaysAsync(string team, int? days, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var teamId = TeamId(team);
            if (days is { } d && d is < MinDeliverableExpiryDays or > MaxDeliverableExpiryDays)
                throw new BusRefusal("bad_days", $"deliverableExpiryDays must be {MinDeliverableExpiryDays} to {MaxDeliverableExpiryDays} days");
            _store.SetDeliverableExpiryDays(teamId, days);
            Log($"team {team}: deliverables expire after {ExpiryDaysOf(teamId)} day(s) without activity");
            return ExpiryDaysOf(teamId);
        }, ct);

    /// <summary>
    /// Extend: the person resets an open deliverable's idle clock (it expires deliverableExpiryDays from now, and a deliverable
    /// waiting on their answer is warned again a day before). An ended one is refused: telling its team something reopens it.
    /// </summary>
    public Task<DeliverableSummary> ExtendDeliverableAsync(string team, long correlation, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var teamId = TeamId(team);
            EnsureTeamDeliverable(teamId, correlation);
            if (_store.DeliverableEnded(correlation))
                throw new BusRefusal("already_ended", "this deliverable has ended; telling its team something in it reopens it");
            var now = _store.Clock.GetUtcNow();
            _store.SetDeliverableExtended(correlation, now);
            Log($"deliverable {correlation} of {team}: extended by the person");
            var row = _store.DeliverablesOf(team, -1).First(w => w.Id == correlation);
            return Summary(teamId, team, row, _store.Pending(), now);
        }, ct);

    /// <summary>The name of the team whose deliverable this is; null when there is no such deliverable.</summary>
    public Task<string?> DeliverableTeamAsync(long correlation, CancellationToken ct = default) =>
        WithGate(() => TeamOf(correlation) is { } id ? _store.Team(id)?.Name : null, ct);

    /// <summary>The expiry warnings in force for a team's deliverables, by deliverable (the Needs-you line on the question). Under the gate.</summary>
    public Task<IReadOnlyDictionary<long, DeliverableExpiryWarning>> ExpiryWarningsAsync(string team, CancellationToken ct = default) =>
        WithGate(() => BusReadModel.ExpiryWarnings(_store, [.. LiveRuns], team), ct);

    /// <summary>Warns and expires as of <paramref name="now"/> (tests call it with their own clock). The number expired.</summary>
    public Task<int> SweepExpiryAsync(DateTimeOffset now, CancellationToken ct = default) => WithGate(() => SweepExpiry(now), ct);

    /// <summary>Called by the pump pass (under the gate), at most every <see cref="ExpirySweepInterval"/>.</summary>
    private void SweepExpiryIfDue()
    {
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

    private int SweepExpiry(DateTimeOffset now)
    {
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
        _store.InTransaction(() =>
        {
            var cancelled = _store.CancelWakes(correlation);
            Publish(new NewMessage(MessageTypes.DeliverableExpired,
                JsonSerializer.Serialize(new
                {
                    team, reason = "expired", detail = $"no activity for {idle.Days} day{(idle.Days == 1 ? "" : "s")}",
                    // The recorded end is the last real activity, not the expiry: expiry adds no time to the deliverable.
                    endedAt = Iso(idle.LastActivity), expiredAt = Iso(now), expiryDays = idle.Days,
                    question = idle.Question?.Seq, wakesCancelled = cancelled,
                }),
                MessageTypes.HostSource, thread[^1].Seq));
        });
        Log($"deliverable {correlation} of {team}: expired (no activity since {Iso(idle.IdleSince)})");
    }

    /// <summary>
    /// The deliverable's idle state as of <paramref name="now"/>, or null when it is not idle: a run of it is active, a
    /// delivery in it is pending (queued or running), a wake is set in it, or an automatic resume is due in it.
    /// </summary>
    private IdleDeliverable? IdleOf(long teamId, long correlation, IReadOnlyList<Message> thread, IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now) =>
        DeliverableIdleness.IdleOf(_store, LiveRuns, teamId, correlation, thread, pending, now);

    /// <summary>One deliverable as the list shows it (bus.deliverables, team_deliverables, the cloud dashboard).</summary>
    private DeliverableSummary Summary(long teamId, string team, (long Id, DateTimeOffset First, DateTimeOffset Last, int Count) w,
        IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now, bool time = true) =>
        _reads.Summary(_store, [.. LiveRuns], r => ActivityOf(r, now), teamId, team, w, pending, now, time);
}
