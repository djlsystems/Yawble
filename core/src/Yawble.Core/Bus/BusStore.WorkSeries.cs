using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>An agent's run (run_records) of a deliverable by a member: from its start to its end (null while it runs), with the member's team, number in it and creation time as stored.</summary>
public sealed record DeliverableRunSpan(long Deliverable, DateTimeOffset Start, DateTimeOffset? End, long Member, long TeamId, long? MemberNumber, string MemberCreated);

/// <summary>
/// A script's run (script_runs, Test runs left out) of a team: from its start to its end (null while it runs), and the
/// deliverable it ran in when a tell started it (the bus run of the script's member that was going when it started), with its number in the team.
/// </summary>
public sealed record ScriptRunSpan(long Id, long TeamId, long? Deliverable, DateTimeOffset Start, DateTimeOffset? End, long? Number);

/// <summary>A host task run's running time for a team: from its start to its end (null while it runs), and the deliverable it is tied to (null: none), with its number in the team.</summary>
public sealed record HostRunSeriesSpan(long Id, long TeamId, long? Deliverable, DateTimeOffset Start, DateTimeOffset? End, long? Number);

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
            SELECT b.correlation_id, r.started_at, r.ended_at, b.member_id, m.team_id, m.number, m.created_at
            FROM run_records r JOIN runs b ON b.id = r.bus_run_id JOIN members m ON m.id = b.member_id
            WHERE m.kind <> 'script' AND b.correlation_id IN (SELECT value FROM json_each($ids));
            """, ("$ids", Ids(deliverables)));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (Instant(r.GetString(1)) is { } start)
                list.Add(new DeliverableRunSpan(r.GetInt64(0), start, r.IsDBNull(2) ? null : Instant(r.GetString(2)) ?? start, r.GetInt64(3),
                    r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt64(5), r.GetString(6)));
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
            SELECT s.id, u.team_id, u.member_id, s.started_by, s.started_at, s.ended_at, s.number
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
                list.Add(new ScriptRunSpan(r.GetInt64(0), r.GetInt64(1), deliverable, start, r.IsDBNull(5) ? null : Instant(r.GetString(5)) ?? start,
                    r.IsDBNull(6) ? null : r.GetInt64(6)));
            }
        }
        return list;
    }

    /// <summary>
    /// The running time of host task runs (host_task_runs, 0027/0086/0088/0106) of a team, started_at to ended_at. Queued,
    /// refused and not-run runs never ran and are left out. A run still 'running' has no end (counted up to now). Any other
    /// run with no ended_at is an interrupted run (or a damaged row) whose end the store does not know: the app's exit is
    /// recorded as its ended_at when the app marks it interrupted, so with none recorded it counts for nothing, never up to now.
    /// </summary>
    public IReadOnlyList<HostRunSeriesSpan> HostRunSeriesSpans()
    {
        var list = new List<HostRunSeriesSpan>();
        try
        {
            using var cmd = Command(
                """
                SELECT team_id, deliverable, started_at, ended_at, state, id, number FROM host_task_runs
                WHERE state IN ('running', 'done', 'stopped', 'interrupted');
                """);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (Instant(r.GetString(2)) is not { } start) continue;
                DateTimeOffset? end = null;
                if (!r.IsDBNull(3)) end = Instant(r.GetString(3)) ?? start;
                else if (r.GetString(4) != "running") continue;
                list.Add(new HostRunSeriesSpan(r.GetInt64(5), r.GetInt64(0), r.IsDBNull(1) || r.GetInt64(1) <= 0 ? null : r.GetInt64(1), start, end,
                    r.IsDBNull(6) ? null : r.GetInt64(6)));
            }
        }
        // A database without host tasks (a store opened on an older schema) has none.
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase)) { }
        return list;
    }

    /// <summary>
    /// Every team that has a uid, archived ones too, by its id here. Arrived: the time an import wrote beside the team's backlog items.
    /// An import writes its own rows before the earlier ones the file carries, so the first row that names this team as its source is this
    /// import's. A team imported with no backlog item (or by an app from before that list) has none: not known, as for a team made here.
    /// </summary>
    public Dictionary<long, Stats.SeriesTeam> SeriesTeams()
    {
        var arrived = new Dictionary<(long Team, string Source), DateTimeOffset?>();
        using (var cmd = Command(
            """
            SELECT team_id, source_team, imported_at FROM backlog_item_origins
            WHERE id IN (SELECT min(id) FROM backlog_item_origins WHERE how = 'import' AND source_team IS NOT NULL GROUP BY team_id, source_team);
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) arrived[(r.GetInt64(0), r.GetString(1))] = r.IsDBNull(2) ? null : Instant(r.GetString(2));
        var teams = new Dictionary<long, Stats.SeriesTeam>();
        using (var cmd = Command("SELECT id, uid, archived_at IS NOT NULL FROM teams WHERE uid IS NOT NULL;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var uid = Yawble.Core.Teams.TeamKeys.UidOf(r.GetFieldValue<byte[]>(1));
                teams[r.GetInt64(0)] = new Stats.SeriesTeam(uid, r.GetInt64(2) != 0, arrived.GetValueOrDefault((r.GetInt64(0), uid.ToString("D"))));
            }
        return teams;
    }

    /// <summary>Every deliverable's team and its number in it, or only these deliverables', by its id here. One statement.</summary>
    public IReadOnlyDictionary<long, (long? Team, long? Number)> DeliverableNumbers(IReadOnlyCollection<long>? only = null)
    {
        var map = new Dictionary<long, (long?, long?)>();
        using var cmd = only is null ? Command("SELECT id, team_id, number FROM deliverable_heads;")
            : Command("SELECT id, team_id, number FROM deliverable_heads WHERE id IN (SELECT value FROM json_each($ids));", ("$ids", Ids(only)));
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetInt64(0)] = (r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2));
        return map;
    }

    /// <summary>A stored time; null when it cannot be read (the row is left out rather than failing the series).</summary>
    private static DateTimeOffset? Instant(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
