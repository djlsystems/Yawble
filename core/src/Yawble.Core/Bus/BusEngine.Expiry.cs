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

    /// <summary>The expiry sweep, called under the gate.</summary>
    private readonly DeliverableExpirySweep _expiry;

    /// <summary>
    /// Called (under the gate: it must not call back into the bus) once per warning, after it is recorded: the core posts
    /// it as a Concierge Update.
    /// </summary>
    public Action<DeliverableExpiryWarning>? ExpiryWarned
    {
        get => _expiry.ExpiryWarned;
        set => _expiry.ExpiryWarned = value;
    }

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
    public Task<int> SweepExpiryAsync(DateTimeOffset now, CancellationToken ct = default) => WithGate(() => _expiry.SweepExpiry(now), ct);

    /// <summary>One deliverable as the list shows it (bus.deliverables, team_deliverables, the cloud dashboard).</summary>
    private DeliverableSummary Summary(long teamId, string team, (long Id, DateTimeOffset First, DateTimeOffset Last, int Count) w,
        IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now, bool time = true) =>
        _reads.Summary(_store, [.. LiveRuns], r => _lease.ActivityOf(r, now), teamId, team, w, pending, now, time);
}
