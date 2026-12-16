using System.Text.Json;

namespace Yawble.Core.Bus;

/// <summary>What the board's sweep of Needs You cards (deliverable ended, backlog item archived) asks of the bus.</summary>
public sealed partial class BusEngine
{
    /// <summary>
    /// The one short summary of a sweep, put in the deliverable's thread for the team's Manager (deliverable_show reads it). It
    /// is a host row that nobody subscribes to: no run starts and an ended deliverable stays ended. Null when the deliverable
    /// has no messages (nothing is written).
    /// </summary>
    public Task<Message?> NoteSweepAsync(string team, long deliverable, string text, CancellationToken ct = default) =>
        WithGate<Message?>(() =>
        {
            var thread = _store.Deliverable(deliverable);
            if (thread.Count == 0) return null;
            return Publish(new NewMessage(MessageTypes.DeliverableSwept, JsonSerializer.Serialize(new { team, text }), MessageTypes.HostSource, thread[^1].Seq));
        }, ct);

    /// <summary>Every unanswered question of the member in the deliverable, open or old: the sweep closes each as obsolete.</summary>
    public Task<IReadOnlyList<long>> QuestionsOfAsync(string team, string member, long deliverable, CancellationToken ct = default) =>
        WithGate<IReadOnlyList<long>>(() =>
        {
            var from = $"{team}/{member}";
            return
            [
                .. _store.OpenDecisions(team).Concat(_store.OldDecisions(team).Select(o => o.Question))
                    .Where(q => q.CorrelationId == deliverable && string.Equals(q.Source, from, StringComparison.OrdinalIgnoreCase))
                    .Select(q => q.Seq).Distinct(),
            ];
        }, ct);
}
