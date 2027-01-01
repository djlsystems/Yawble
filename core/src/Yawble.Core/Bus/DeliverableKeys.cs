using Yawble.Core.Stats;

namespace Yawble.Core.Bus;

/// <summary>
/// The key of a deliverable (<see cref="WorkKeys"/>), for everything that names one across computers: stats.workSeries and org.summary.
/// It reads nothing: the caller gives what it read.
/// </summary>
/// <param name="uids">The uid of every team here that has one, by the team's id.</param>
/// <param name="numbers">The deliverables' own team and number in it, by the deliverable's id.</param>
internal sealed class DeliverableKeys(IReadOnlyDictionary<long, Guid> uids, IReadOnlyDictionary<long, (long? Team, long? Number)> numbers)
{
    /// <summary>
    /// The deliverable's team and number as its own row has them. A row whose team was deleted here counts with the team it is shown
    /// for (<paramref name="shownTeam"/>, one of the same name) and keeps its number: when that is the same team, come back by a move, the row is
    /// a second copy of a piece the team brought with it, and has its key. A row that never had a team has no number (an export carries none).
    /// </summary>
    /// <returns>Own: the row is the team's own, not one a deleted team left.</returns>
    public (long Team, long? Number, bool Own) RowOf(long deliverable, long shownTeam) =>
        !numbers.TryGetValue(deliverable, out var n) || n.Team is not { } team ? (shownTeam, null, false)
        : uids.ContainsKey(team) ? (team, n.Number, true) : (shownTeam, n.Number, false);

    /// <summary>The key; null when the team has no uid. A row without a number has a key of this computer only.</summary>
    public string? Of(long deliverable, long shownTeam, DateTimeOffset first)
    {
        var (team, number, _) = RowOf(deliverable, shownTeam);
        return uids.TryGetValue(team, out var uid) ? WorkKeys.Of(uid, WorkKeys.Deliverable, number, deliverable, first) : null;
    }

    /// <summary>The key when another computer can have the same deliverable; null for a team without a uid and for a row without a number.</summary>
    public string? SharedOf(long deliverable, long shownTeam, DateTimeOffset first) =>
        RowOf(deliverable, shownTeam).Number is null ? null : Of(deliverable, shownTeam, first);
}
