namespace Yawble.Core.Bus;

/// <summary>
/// A host task run going now (running or queued), as the team list, the member cards and the status tools count it: a
/// program run on this computer for the team is the team's activity even when no agent runs.
/// </summary>
/// <param name="RequestedBy">Who asked ("Team/Member", a Concierge or companion key); null for the person's own run.</param>
/// <param name="StartedAt">When it started; for a queued run, when it was queued (as stored).</param>
public sealed record HostRunNow(long RunId, long TeamId, string Task, string State, string StartedAt, string? RequestedBy, long? Deliverable, long? WaitsFor, string? Values)
{
    public bool Running => State == "running";

    /// <summary>A request waiting on another run instead of running itself: that run and why, as on the run's record. Null otherwise.</summary>
    public long? CoveredByRunId { get; init; }
    public string? CoveredRelation { get; init; }
    public string? CoveredCommit { get; init; }
    public string? CoveringCommit { get; init; }
}

/// <summary>The host task runs going now (host_task_runs, 0027/0086/0088), read beside the bus's own rows.</summary>
public sealed partial class BusStore
{
    /// <summary>Every host task run running or queued now, every team's: running first (oldest start first), then queued in queue order.</summary>
    public IReadOnlyList<HostRunNow> HostRunsNow()
    {
        try { return ReadHostRunsNow(); }
        // A database without host tasks (a store opened on an older schema) has none going.
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase)) { return []; }
    }

    private List<HostRunNow> ReadHostRunsNow()
    {
        using var cmd = Command("""
            SELECT id, team_id, task_name, state, started_at, requested_by, deliverable, waits_for_run_id, param_values,
                covered_by_run_id, covered_relation, covered_commit, covering_commit
            FROM host_task_runs WHERE state IN ('running', 'queued')
            ORDER BY state = 'queued', CASE WHEN state = 'running' THEN started_at END, id;
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<HostRunNow>();
        while (r.Read())
            list.Add(new HostRunNow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) || r.GetInt64(6) <= 0 ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8))
            {
                CoveredByRunId = r.IsDBNull(9) ? null : r.GetInt64(9), CoveredRelation = r.IsDBNull(10) ? null : r.GetString(10),
                CoveredCommit = r.IsDBNull(11) ? null : r.GetString(11), CoveringCommit = r.IsDBNull(12) ? null : r.GetString(12),
            });
        return list;
    }
}
