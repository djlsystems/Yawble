using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The stall field of a deliverable row and of a team row, from the stall watcher's gate-free read
/// (<see cref="BusEngine.StallsNow"/>). Null when the deliverable (or no deliverable of the team) is shown as stalled.
/// </summary>
internal static class StallJson
{
    /// <summary>A deliverable's stall: { stalledSince (ISO, UTC), nudges (in the last 2h), raised }; null when it is not shown as stalled.</summary>
    public static JsonObject? Of(IReadOnlyDictionary<long, StallShown> stalls, long deliverable) =>
        stalls.TryGetValue(deliverable, out var s) ? Node(s.State) : null;

    /// <summary>
    /// A team's stall: the one of its deliverables stalled longest, as <see cref="Of"/> gives it plus { deliverable, count }
    /// (how many of its deliverables are stalled); null when none is.
    /// </summary>
    public static JsonObject? OfTeam(IReadOnlyDictionary<long, StallShown> stalls, long teamId)
    {
        var mine = stalls.Values.Where(s => s.TeamId == teamId)
            .OrderBy(s => s.State.Since ?? DateTimeOffset.MaxValue).ThenBy(s => s.State.Deliverable).ToList();
        if (mine.Count == 0) return null;
        var node = Node(mine[0].State);
        node["deliverable"] = mine[0].State.Deliverable;
        node["count"] = mine.Count;
        return node;
    }

    private static JsonObject Node(DeliverableStall s) => new()
    {
        ["stalledSince"] = s.Since?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["nudges"] = s.Nudges,
        ["raised"] = s.Raised,
    };
}
