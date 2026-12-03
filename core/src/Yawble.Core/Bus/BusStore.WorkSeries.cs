using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>An agent's run (run_records) of a deliverable by a member: from its start to its end (null while it runs).</summary>
public sealed record DeliverableRunSpan(long Deliverable, DateTimeOffset Start, DateTimeOffset? End, long Member);

/// <summary>
/// A script's run (script_runs, Test runs left out) of a team: from its start to its end (null while it runs), and the
/// deliverable it ran in when a tell started it (the bus run of the script's member that was going when it started).
/// </summary>
public sealed record ScriptRunSpan(long Id, long TeamId, long? Deliverable, DateTimeOffset Start, DateTimeOffset? End);

/// <summary>stats.workSeries' reads: the agents' runs of deliverables and the scripts' runs, each in one statement.</summary>
public sealed partial class BusStore
{
    /// <summary>
    /// The agents' runs of these deliverables: run_records tied to a bus run (runs.correlation_id is the deliverable) of an
    /// agent member. A script's member is left out (its time is the script's), and so are interactive sessions (no bus run).
    /// </summary>
    public IReadOnlyList<DeliverableRunSpan> AgentRunSpans(IReadOnlyCollection<long> deliverables)
    {
        var list = new List<DeliverableRunSpan>();
        if (deliverables.Count == 0) return list;
        using var cmd = Command(
            """
            SELECT b.correlation_id, r.started_at, r.ended_at, b.member_id
            FROM run_records r JOIN runs b ON b.id = r.bus_run_id JOIN members m ON m.id = b.member_id
            WHERE m.kind <> 'script' AND b.correlation_id IN (SELECT value FROM json_each($ids));
            """, ("$ids", Ids(deliverables)));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (Instant(r.GetString(1)) is { } start)
                list.Add(new DeliverableRunSpan(r.GetInt64(0), start, r.IsDBNull(2) ? null : Instant(r.GetString(2)) ?? start, r.GetInt64(3)));
        return list;
    }

    /// <summary>
    /// Every script run but the Test runs (test = 1) and the skipped ones (never ran). A run a tell started ("tell") is the
    /// deliverable's that the tell's bus run belongs to: the run of the script's member going when the script run started.
    /// </summary>
    public IReadOnlyList<ScriptRunSpan> ScriptRunSpans()
    {
        var busRuns = new Dictionary<long, List<(long Deliverable, DateTimeOffset Start, DateTimeOffset? End)>>();
        using (var cmd = Command(
            """
            SELECT b.member_id, b.correlation_id, b.started_at, b.ended_at
            FROM runs b JOIN members m ON m.id = b.member_id WHERE m.kind = 'script';
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                if (Instant(r.GetString(2)) is { } start)
                {
                    if (!busRuns.TryGetValue(r.GetInt64(0), out var runs)) busRuns[r.GetInt64(0)] = runs = [];
                    runs.Add((r.GetInt64(1), start, r.IsDBNull(3) ? null : Instant(r.GetString(3))));
                }
        }
        var list = new List<ScriptRunSpan>();
        using (var cmd = Command(
            """
            SELECT s.id, u.team_id, u.member_id, s.started_by, s.started_at, s.ended_at
            FROM script_runs s JOIN script_uses u ON u.id = s.use_id
            WHERE s.test = 0 AND s.status <> 'skipped';
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (Instant(r.GetString(4)) is not { } start) continue;
                long? deliverable = null;
                if (r.GetString(3) == "tell" && busRuns.TryGetValue(r.GetInt64(2), out var runs))
                    deliverable = runs.Where(b => b.Start <= start && (b.End is not { } e || e >= start))
                        .OrderByDescending(b => b.Start).Select(b => (long?)b.Deliverable).FirstOrDefault();
                list.Add(new ScriptRunSpan(r.GetInt64(0), r.GetInt64(1), deliverable, start, r.IsDBNull(5) ? null : Instant(r.GetString(5)) ?? start));
            }
        }
        return list;
    }

    /// <summary>A stored time; null when it cannot be read (the row is left out rather than failing the series).</summary>
    private static DateTimeOffset? Instant(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
