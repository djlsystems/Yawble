namespace Yawble.Core.Bus;

/// <summary>
/// A member whose read position is past the end of the message log gets nothing that is sent to it, a nudge included, so
/// the watcher has to see it for itself.
/// </summary>
internal sealed partial class DeliverableStallWatch
{
    private object? _pastEndReadFor;
    private IReadOnlyList<BusStore.PastEndCursor> _pastEnd = [];

    /// <summary>
    /// The team's facts with its members that cannot receive. The positions are read once for a <paramref name="check"/>
    /// (any object of that check's own), in one statement, however many teams and members there are.
    /// </summary>
    private StallFacts WithCursorsPastEnd(StallFacts facts, IReadOnlyList<MemberRef> members, object check)
    {
        if (!ReferenceEquals(_pastEndReadFor, check))
        {
            _pastEnd = _store.CursorsPastEnd();
            _pastEndReadFor = check;
        }
        if (_pastEnd.Count == 0) return facts;
        var names = members.Where(m => _pastEnd.Any(c => string.Equals(c.Subscriber, m.Qualified, StringComparison.OrdinalIgnoreCase)))
            .Select(m => m.Name).ToList();
        return names.Count == 0 ? facts : facts with { CannotReceive = DeliverableStallRules.CannotReceiveWords(names) };
    }
}
