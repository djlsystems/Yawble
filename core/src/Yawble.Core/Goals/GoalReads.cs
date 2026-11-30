using Yawble.Core.Bus;
using static Yawble.Core.Bus.BusFacts;

namespace Yawble.Core.Goals;

/// <summary>What the goals read of the deliverables, from the store given. Nothing here keeps or changes state.</summary>
internal static class GoalReads
{
    /// <summary>
    /// Every team's deliverable (or just <paramref name="only"/>) with its overall time's span, newest activity first: from its
    /// first message to its end (an expired one ends at its last activity), open ones to now. Read from <paramref name="store"/>:
    /// a change reads the bus store under the gate, a screen its reader.
    /// </summary>
    internal static IReadOnlyList<DeliverableSpan> DeliverableSpans(BusStore store, long? only = null)
    {
        var teams = store.Teams();
        var members = store.AllMembers();
        var byQualified = members.GroupBy(m => m.Qualified, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var heads = HeadsOfTeams(store.DeliverableHeads(), teams.ToDictionary(t => t.Id), teams.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase),
            byQualified, teamId: null, only);
        return [.. heads.Select(h => new DeliverableSpan(h.Head.Id, h.Head.First, h.Head.Ended ? h.Head.SpanEnd ?? h.Head.EndAt ?? h.Head.Last : null))];
    }
}
