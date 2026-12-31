namespace Yawble.Core.Bus;

/// <summary>The reads behind deliverable_digest and the retro item.</summary>
public sealed partial class BusStore
{
    /// <summary>The runs of one deliverable, oldest first.</summary>
    public IReadOnlyList<RunRow> RunsOf(long correlation)
    {
        using var cmd = Command(
            """
            SELECT id, member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at, reason, failure_class
            FROM runs WHERE correlation_id = $c ORDER BY id;
            """, ("$c", correlation));
        using var r = cmd.ExecuteReader();
        var list = new List<RunRow>();
        while (r.Read())
        {
            list.Add(new RunRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt32(5),
                r.GetString(6), r.GetString(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
                r.IsDBNull(11) ? null : r.GetString(11)));
        }
        return list;
    }

    /// <summary>The payload marker of a checkpoint retro item (a look back at part of a deliverable still open): its value is the first seq it covers.</summary>
    public const string RetroSinceField = "retroSince";

    /// <summary>The checkpoint item's last seq covered.</summary>
    public const string RetroUntilField = "retroUntil";

    /// <summary>Whether a final retro item was ever queued for this deliverable (an instruction whose payload's retroOf names it; a checkpoint item does not count).</summary>
    public bool RetroQueued(long correlation) =>
        Scalar<long>(
            "SELECT count(*) FROM messages WHERE type LIKE 'agent.instruction.%' AND json_valid(payload) AND json_extract(payload, '$.retroOf') = $c " +
            "AND json_extract(payload, '$.retroUntil') IS NULL;",
            ("$c", correlation)) > 0;

    /// <summary>A checkpoint retro item of an open deliverable: when it was queued and the last seq of the deliverable it covers.</summary>
    public sealed record RetroCheckpoint(long Seq, DateTimeOffset At, long Since, long Until);

    /// <summary>The newest checkpoint retro item queued for this deliverable; null when none.</summary>
    public RetroCheckpoint? LastRetroCheckpoint(long correlation)
    {
        using var cmd = Command(
            "SELECT seq, occurred_at, json_extract(payload, '$.retroSince'), json_extract(payload, '$.retroUntil') FROM messages " +
            "WHERE type LIKE 'agent.instruction.%' AND json_valid(payload) AND json_extract(payload, '$.retroOf') = $c " +
            "AND json_extract(payload, '$.retroUntil') IS NOT NULL ORDER BY seq DESC LIMIT 1;", ("$c", correlation));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new RetroCheckpoint(r.GetInt64(0),
            DateTimeOffset.Parse(r.GetString(1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
            r.IsDBNull(2) ? 0 : r.GetInt64(2), r.GetInt64(3));
    }

    /// <summary>The window a retro item covers when it is a checkpoint item (its payload's retroSince and retroUntil); null otherwise.</summary>
    public static (long Since, long Until)? CheckpointWindowOf(Message m)
    {
        if (RetroOf(m) is null || !m.Payload.Contains("\"retroUntil\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(m.Payload);
            var root = doc.RootElement;
            return root.TryGetProperty(RetroUntilField, out var u) && u.TryGetInt64(out var until)
                ? (root.TryGetProperty(RetroSinceField, out var s) && s.TryGetInt64(out var since) ? since : 0, until) : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// Whether this deliverable's retrospective was ever taken care of: a retro item queued for it (<see cref="RetroQueued"/>), or a
    /// Manager's run that declared it, read its digest and ended well (its agent.completed payload's retroDone names it).
    /// </summary>
    public bool RetroHandled(long correlation) =>
        RetroQueued(correlation) || Scalar<long>(
            "SELECT count(*) FROM messages WHERE type = 'agent.completed' AND instr(payload, '\"retroDone\"') > 0 AND json_valid(payload) " +
            "AND json_extract(payload, '$.retroDone') = $c;", ("$c", correlation)) > 0;

    /// <summary>
    /// The deliverables an ended run declared complete: deliverable.completed rows of its deliverable sent by its member under its
    /// causation. Used for the runs a stop cut off, whose retrospective in the run cannot have been done.
    /// </summary>
    public IReadOnlyList<long> DeclaredBy(RunRow run, string qualified)
    {
        var own = Deliverable(run.CorrelationId).Where(m => m.Type == MessageTypes.DeliverableCompleted && m.CausationSeq == run.CausationSeq
            && string.Equals(m.Source, qualified, StringComparison.OrdinalIgnoreCase)).Select(m => m.CorrelationId);
        // Another deliverable of the team completed by this very run: its row lies in that deliverable's thread, and carries
        // where it was completed from and the run's id (an earlier run's completion names another run).
        using var cmd = Command(
            "SELECT correlation_id FROM messages WHERE type = $t AND source = $s COLLATE NOCASE AND json_valid(payload) " +
            "AND json_extract(payload, '$.completedFrom') = $from AND json_extract(payload, '$.runId') = $run ORDER BY seq;",
            ("$t", MessageTypes.DeliverableCompleted), ("$s", qualified), ("$from", run.CorrelationId), ("$run", run.Id));
        using var r = cmd.ExecuteReader();
        var named = new List<long>();
        while (r.Read()) named.Add(r.GetInt64(0));
        return [.. own.Concat(named).Distinct()];
    }

    /// <summary>
    /// Which of these deliverables are retrospectives (their root is a retro item), each with the deliverable it looks back on.
    /// One statement: the roots by seq.
    /// </summary>
    public IReadOnlyDictionary<long, long> RetroRoots(IReadOnlyCollection<long> deliverables)
    {
        var map = new Dictionary<long, long>();
        if (deliverables.Count == 0) return map;
        using var cmd = Command(
            "SELECT seq, type, payload FROM messages WHERE seq IN (SELECT value FROM json_each($ids)) AND instr(payload, '\"retroOf\"') > 0;",
            ("$ids", Ids(deliverables)));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (RetroOf(r.GetString(1), r.GetString(2)) is { } of) map[r.GetInt64(0)] = of;
        return map;
    }

    /// <summary>When the last lessons review was queued for this team (a Manager instruction whose payload's lessonsReview names it); null before the first.</summary>
    public DateTimeOffset? LastLessonsReview(long teamId)
    {
        var at = Scalar<string?>(
            "SELECT max(occurred_at) FROM messages WHERE type LIKE 'agent.instruction.%' AND instr(payload, '\"lessonsReview\"') > 0 " +
            "AND json_valid(payload) AND json_extract(payload, '$.lessonsReview') = $t;", ("$t", teamId));
        return at is null ? null : DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
    }

    /// <summary>The team a lessons-review item is for, when this message is one (its payload's lessonsReview); null otherwise.</summary>
    public static long? LessonsReviewOf(Message m) => LessonsReviewOf(m.Type, m.Payload);

    /// <summary><see cref="LessonsReviewOf(Message)"/> from a message's type and payload.</summary>
    public static long? LessonsReviewOf(string type, string payload)
    {
        if (!type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) || !payload.Contains("\"lessonsReview\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("lessonsReview", out var v) && v.TryGetInt64(out var id) ? id : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The deliverable a retro item is for, when this message is one (its payload's retroOf); null otherwise.</summary>
    public static long? RetroOf(Message m) => RetroOf(m.Type, m.Payload);

    /// <summary><see cref="RetroOf(Message)"/> from a message's type and payload.</summary>
    public static long? RetroOf(string type, string payload)
    {
        if (!type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) || !payload.Contains("\"retroOf\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("retroOf", out var v) && v.TryGetInt64(out var id) ? id : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
