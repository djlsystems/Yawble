namespace Yawble.Core.Bus;

/// <summary>
/// At start: a read position past the end of the message log (an import of a team from a computer with a longer log
/// left them so) goes back to the end, and what it passed over is delivered where it is still wanted.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>
    /// Corrects every read position past the end of the log, each with one log line. Under the gate, before anything
    /// appends to the log or pumps it. A database with none is only read.
    /// </summary>
    private void RepairCursorsPastTheEnd()
    {
        if (_store.CursorsPastEnd().Count == 0) return;
        var lines = new List<string>();
        _store.InTransaction(() =>
        {
            var stale = _store.CursorsPastEnd();
            var subscriptions = _store.Subscriptions();
            var imports = _store.ImportedRanges();
            foreach (var cursor in stale)
            {
                var delivered = 0;
                var unknown = false;
                if (_store.MemberBySubscriber(cursor.Subscriber) is { } member && subscriptions.TryGetValue(cursor.Subscriber, out var types))
                {
                    // The import that brought the member's team: nothing it passed over is older than its last message.
                    var own = imports.Where(r => _store.TeamBeganADeliverableIn(member.TeamId, r.First, r.Last)).Select(r => r.Last).ToList();
                    if (own.Count == 0) unknown = true; // what is history cannot be told from what is not: nothing is delivered
                    else
                    {
                        foreach (var message in PassedOver(member, types, own.Max(), cursor.LogEnd, imports))
                        {
                            _store.AddPending(cursor.Subscriber, message.Seq);
                            delivered++;
                        }
                    }
                }
                _store.SetCursorBack(cursor.Subscriber, cursor.LogEnd);
                lines.Add($"read position of {cursor.Subscriber} was past the end of the message log: moved from {cursor.Position} to {cursor.LogEnd}, "
                    + $"{delivered} passed-over message(s) delivered" + (unknown ? " (no import of its team is on record, so none is delivered)" : ""));
            }
        });
        foreach (var line in lines) Log(line);
    }

    /// <summary>
    /// What the member still has to get of the messages after <paramref name="after"/>: what the pump would have
    /// delivered, in deliverables that have not ended, without imported history and what it has already. Of the stall
    /// watcher's nudges, none for a deliverable with an instruction of its own to deliver, else the newest.
    /// </summary>
    private IEnumerable<Message> PassedOver(MemberRef member, IReadOnlyList<string> types, long after, long end,
        IReadOnlyList<(long First, long Last)> imports)
    {
        var had = _store.DeliveredTo(member);
        var open = new Dictionary<long, bool>();
        bool Open(long deliverable) =>
            open.TryGetValue(deliverable, out var known) ? known : open[deliverable] = !_store.DeliverableEnded(deliverable);

        var due = _store.MessagesAfter(after, end, types)
            .Where(m => !had.Contains(m.Seq) && CanDeliver(member.Qualified, m)
                && !imports.Any(r => m.Seq >= r.First && m.Seq <= r.Last) && Open(m.CorrelationId))
            .ToList();
        var told = due.Where(m => m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) && !DeliverableStallRules.IsNudge(m))
            .Select(m => m.CorrelationId).ToHashSet();
        var nudges = due.Where(m => DeliverableStallRules.IsNudge(m) && !told.Contains(m.CorrelationId))
            .GroupBy(m => m.CorrelationId).Select(g => g.Max(m => m.Seq)).ToHashSet();
        return due.Where(m => !DeliverableStallRules.IsNudge(m) || nudges.Contains(m.Seq));
    }
}
