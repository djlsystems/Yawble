namespace Yawble.Core.Bus;

/// <summary>
/// The reads and the one write behind a read position that stands past the end of the message log: such a subscriber is
/// passed over by the pump, every message up to that position for good.
/// </summary>
public sealed partial class BusStore
{
    // The highest number the log has given: the newest row's, or more when the newest rows were deleted (AUTOINCREMENT
    // never gives a number again, so a position up to it passes over nothing that is still to come).
    private const string LogEndSql =
        "max(coalesce((SELECT max(seq) FROM messages), 0), coalesce((SELECT max(seq) FROM sqlite_sequence WHERE name = 'messages'), 0))";

    /// <summary>A subscriber whose read position is past the end of the log.</summary>
    public sealed record PastEndCursor(string Subscriber, long Position, long LogEnd);

    /// <summary>The read positions past the end of the log, in subscriber order. One statement.</summary>
    public IReadOnlyList<PastEndCursor> CursorsPastEnd()
    {
        using var cmd = Command($"SELECT subscriber, position, {LogEndSql} FROM cursors WHERE position > {LogEndSql} ORDER BY subscriber;");
        using var r = cmd.ExecuteReader();
        var list = new List<PastEndCursor>();
        while (r.Read()) list.Add(new PastEndCursor(r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>Sets a read position, backwards too (<see cref="AdvanceCursor"/> only ever moves it on).</summary>
    public void SetCursorBack(string subscriber, long position) =>
        Exec("UPDATE cursors SET position = $p WHERE subscriber = $s;", ("$p", position), ("$s", subscriber));

    /// <summary>The ranges of message numbers that imports brought in (the board keeps them), as first and last.</summary>
    public IReadOnlyList<(long First, long Last)> ImportedRanges()
    {
        using var cmd = Command(
            "SELECT json_extract(j.value, '$[0]'), json_extract(j.value, '$[1]') FROM app_meta a, json_each(a.value) j WHERE a.key = $k;",
            ("$k", Board.BoardStore.ImportedKey));
        using var r = cmd.ExecuteReader();
        var list = new List<(long, long)>();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetInt64(1)));
        return list;
    }

    /// <summary>
    /// Whether one of the team's deliverables began in this range of message numbers. By the team's id, which a rename
    /// keeps; the messages themselves keep the name the team had when they were written.
    /// </summary>
    public bool TeamBeganADeliverableIn(long teamId, long first, long last) =>
        Scalar<long>("SELECT count(*) FROM deliverable_teams WHERE team_id = $t AND deliverable BETWEEN $f AND $l;",
            ("$t", teamId), ("$f", first), ("$l", last)) > 0;

    /// <summary>The messages a member has waiting, or a run of its own has carried.</summary>
    public IReadOnlySet<long> DeliveredTo(MemberRef member)
    {
        using var cmd = Command(
            """
            SELECT seq FROM pending_deliveries WHERE subscriber = $s
            UNION SELECT i.seq FROM run_items i JOIN runs r ON r.id = i.run_id WHERE r.member_id = $m
            UNION SELECT causation_seq FROM runs WHERE member_id = $m;
            """, ("$s", member.Qualified), ("$m", member.Id));
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }
}
