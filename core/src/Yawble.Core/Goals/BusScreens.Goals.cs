using Yawble.Core.Goals;
using static Yawble.Core.Goals.GoalReads;

namespace Yawble.Core.Bus;

/// <summary>The Goals page's reads: rows alone, read on the store's reader beside the gate.</summary>
public sealed partial class BusScreens
{
    /// <summary>Every goal with its deliverables, and the Unassigned ones. Only deliverables of a team count (as on the Deliverables page).</summary>
    public Task<GoalsOverview> GoalsOverviewAsync(CancellationToken ct = default) => ReadRowsAsync(store =>
    {
        var now = store.Clock.GetUtcNow();
        var spans = DeliverableSpans(store);
        var assigned = store.DeliverableGoals();
        var byGoal = spans.Where(s => assigned.ContainsKey(s.Id)).GroupBy(s => assigned[s.Id]).ToDictionary(g => g.Key, g => g.ToList());
        var entries = store.Goals().Select(g =>
        {
            var mine = byGoal.GetValueOrDefault(g.Id) ?? [];
            return new GoalEntry(g, [.. mine.Select(s => s.Id)], mine.Count(s => s.Open), GoalTime.Of(mine, now));
        }).ToList();
        var none = spans.Where(s => !assigned.ContainsKey(s.Id)).ToList();
        return new GoalsOverview(entries, new GoalTotals([.. none.Select(s => s.Id)], none.Count(s => s.Open), GoalTime.Of(none, now)), now);
    }, ct);

    /// <summary>Which goal each deliverable has (deliverable id to goal), and every goal by id: what a Deliverables page row shows.</summary>
    public Task<(IReadOnlyDictionary<long, long> Assigned, IReadOnlyDictionary<long, Goal> Goals)> DeliverableGoalsAsync(CancellationToken ct = default) =>
        ReadRowsAsync(store => (store.DeliverableGoals(), (IReadOnlyDictionary<long, Goal>)store.Goals().ToDictionary(g => g.Id)), ct);
}
