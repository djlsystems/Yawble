namespace Yawble.Core.Bus;

/// <summary>
/// What a deliverable's end by the person (closed) or by the app (expired) does to the work queued in it: the queued
/// deliveries are dropped with the queue places they alone held, and the scheduler asks how it ended before it starts
/// anything of it.
/// </summary>
public sealed partial class BusStore
{
    /// <summary>
    /// Drops every delivery of the deliverable that has not started, for any subscriber, and the run queue place of each
    /// member that has no other undelivered work left. Deliveries a running run holds stay: that run's end removes them.
    /// The number of deliveries dropped.
    /// </summary>
    public int DropQueuedWorkOf(long correlation)
    {
        var subscribers = new List<string>();
        using (var cmd = Command(
            """
            SELECT DISTINCT p.subscriber FROM pending_deliveries p JOIN messages m ON m.seq = p.seq
            WHERE p.started = 0 AND m.correlation_id = $c;
            """, ("$c", correlation)))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read()) subscribers.Add(r.GetString(0));
        }
        if (subscribers.Count == 0) return 0;
        var dropped = ExecCount(
            "DELETE FROM pending_deliveries WHERE started = 0 AND seq IN (SELECT seq FROM messages WHERE correlation_id = $c);",
            ("$c", correlation));
        foreach (var subscriber in subscribers)
        {
            Exec(
                """
                DELETE FROM run_queue WHERE kind = 'run'
                AND member_id IN (SELECT m.id FROM members m JOIN teams t ON t.id = m.team_id WHERE lower(t.name || '/' || m.name) = lower($s))
                AND NOT EXISTS (SELECT 1 FROM pending_deliveries WHERE subscriber = $s AND started = 0);
                """, ("$s", subscriber));
        }
        return dropped;
    }

    /// <summary>
    /// The deliverable's newest end when the person closed it or the app expired it: that end's seq, and whether the
    /// deliverable is still ended (no instruction since). Null when it never ended, or its newest end is a completion.
    /// One row read.
    /// </summary>
    public (long EndSeq, bool StillEnded)? StoppingEndOf(long correlation)
    {
        using var cmd = Command(
            """
            SELECT h.last_end, CASE WHEN h.last_instr IS NULL OR h.last_instr < h.last_end THEN 1 ELSE 0 END
            FROM deliverable_heads h JOIN messages m ON m.seq = h.last_end
            WHERE h.id = $c AND m.type IN ($closed, $expired);
            """, ("$c", correlation), ("$closed", MessageTypes.DeliverableClosed), ("$expired", MessageTypes.DeliverableExpired));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetInt64(1) != 0) : null;
    }

    /// <summary>Drops one delivery that has not started.</summary>
    public void DropPending(string subscriber, long seq) =>
        Exec("DELETE FROM pending_deliveries WHERE subscriber = $s AND seq = $q AND started = 0;", ("$s", subscriber), ("$q", seq));
}
