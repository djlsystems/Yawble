using System.Globalization;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Board;

/// <summary>
/// When the work of a backlog item ended. A deliverable's end is read from the bus log: its newest completed, closed or
/// expired message, which new work (an instruction after it) reopens. The deliverables of an item are those it was
/// dispatched as and those whose cards carry it (work done under another deliverable than the dispatched one).
/// </summary>
public sealed partial class BoardStore
{
    /// <summary>How a deliverable ended: completed, closed or expired, and when (UTC, ISO). Reopened: new work came after the end.</summary>
    public sealed record DeliverableEnd(long Deliverable, string How, string At, string? ReopenedAt)
    {
        /// <summary>New work (an instruction) came after the end.</summary>
        public bool Reopened => ReopenedAt is not null;
    }

    /// <summary>One deliverable that holds work of an item: where it came from and how it stands.</summary>
    public sealed record InvolvedDeliverable(long Deliverable, string Team, bool Dispatched, int Cards, DeliverableEnd? End)
    {
        /// <summary>No end recorded, or new work after it.</summary>
        public bool Open => End is null || End.Reopened;
    }

    /// <summary>
    /// Completion of an item: the newest completed end among its deliverables (not one reopened since; closed and expired
    /// are not completion). Null times when nothing completed: an item marked by hand gets none made up.
    /// </summary>
    /// <param name="CompletedElsewhere">The completing deliverable is not one the item was dispatched as.</param>
    /// <param name="OpenWorkDeliverable">A deliverable of the item that is open and newer than the completing one (or null).</param>
    public sealed record ItemWork(
        string? CompletedAt, long? CompletedDeliverable, string? CompletedTeam, bool CompletedElsewhere,
        long? OpenWorkDeliverable, string? OpenWorkTeam, IReadOnlyList<InvolvedDeliverable> Involved);

    /// <summary>The end of each of these deliverables that has one. One statement.</summary>
    public IReadOnlyDictionary<long, DeliverableEnd> EndsOf(IReadOnlyCollection<long> deliverables)
    {
        var ends = new Dictionary<long, DeliverableEnd>();
        if (deliverables.Count == 0) return ends;
        foreach (var e in Query(
                     """
                     SELECT e.correlation_id, e.type, e.occurred_at,
                            (SELECT max(i.occurred_at) FROM messages i WHERE i.correlation_id = e.correlation_id AND i.seq > e.seq AND i.type LIKE $ip || '%')
                     FROM messages e
                     WHERE e.correlation_id IN (SELECT value FROM json_each($ids))
                       AND e.type IN ($done, $closed, $expired)
                       AND e.seq = (SELECT max(x.seq) FROM messages x WHERE x.correlation_id = e.correlation_id AND x.type IN ($done, $closed, $expired));
                     """,
                     r => new DeliverableEnd(r.GetInt64(0),
                         r.GetString(1) == MessageTypes.DeliverableClosed ? "closed" : r.GetString(1) == MessageTypes.DeliverableExpired ? "expired" : "completed",
                         r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)),
                     ("$ids", Ids(deliverables)), ("$ip", MessageTypes.InstructionPrefix), ("$done", MessageTypes.DeliverableCompleted),
                     ("$closed", MessageTypes.DeliverableClosed), ("$expired", MessageTypes.DeliverableExpired)))
            ends[e.Deliverable] = e;
        return ends;
    }

    /// <summary>
    /// The work of each of these items, by id: three statements for any number of items (dispatches, cards, ends).
    /// </summary>
    public IReadOnlyDictionary<long, ItemWork> WorkOfItems(IReadOnlyCollection<ItemRow> items)
    {
        var result = new Dictionary<long, ItemWork>();
        if (items.Count == 0) return result;
        var wanted = items.Select(i => i.Id).ToHashSet();
        var ids = Ids(wanted);
        // item -> deliverable -> (team, dispatched, cards)
        var held = wanted.ToDictionary(id => id, _ => new Dictionary<long, (string Team, bool Dispatched, int Cards)>());
        foreach (var (item, team, deliverable) in Query(
                     $"SELECT item_id, {TeamLink.NameOf("team_id", "team")}, deliverable FROM backlog_dispatches WHERE item_id IN (SELECT value FROM json_each($ids));",
                     r => (r.GetInt64(0), r.GetString(1), r.GetInt64(2)), ("$ids", ids)))
            held[item][deliverable] = (team, true, held[item].TryGetValue(deliverable, out var seen) ? seen.Cards : 0);
        foreach (var i in items)
            if (i.DispatchedDeliverable is { } w && !held[i.Id].ContainsKey(w)) held[i.Id][w] = (i.DispatchedTeam ?? "", true, 0);
        foreach (var (item, team, w) in Query(
                     $"SELECT item, {TeamLink.NameOf("team_id", "team")}, deliverable FROM board_cards WHERE item IS NOT NULL AND deliverable IS NOT NULL;",
                     r => (r.GetString(0), r.GetString(1), r.GetInt64(2))))
        {
            if (ItemId(item) is not { } id || !held.TryGetValue(id, out var of)) continue;
            of[w] = of.TryGetValue(w, out var known) ? (known.Team, known.Dispatched, known.Cards + 1) : (team, false, 1);
        }
        var ends = EndsOf([.. held.Values.SelectMany(d => d.Keys).Distinct()]);
        foreach (var i in items)
        {
            var involved = held[i.Id]
                .Select(kv => new InvolvedDeliverable(kv.Key, kv.Value.Team, kv.Value.Dispatched, kv.Value.Cards, ends.GetValueOrDefault(kv.Key)))
                .OrderBy(d => d.Deliverable).ToList();
            var completed = involved.Where(d => d.End is { How: "completed", Reopened: false })
                .OrderByDescending(d => Time(d.End!.At)).ThenByDescending(d => d.Deliverable).FirstOrDefault();
            var open = completed is null ? null : involved.Where(d => d.Open && d.Deliverable != completed.Deliverable
                    && (d.Deliverable > completed.Deliverable || string.CompareOrdinal(d.End?.ReopenedAt, completed.End!.At) > 0)).OrderByDescending(d => d.Deliverable).FirstOrDefault();
            result[i.Id] = new ItemWork(
                completed?.End!.At, completed?.Deliverable, completed?.Team, completed is not null && !completed.Dispatched,
                open?.Deliverable, open?.Team, involved);
        }
        return result;
    }
}
