using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>
/// Work that must not be stranded: an agent or model change wakes the team's open deliverables nobody is working, in place,
/// and a deliverable is not declared complete while its backlog item's cards are not all Done.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>Marks the wake a Manager gets in an open deliverable when the person changed the team's agents or models.</summary>
    public const string AgentChangeWakeMarker = "agentChangeWake";

    /// <summary>
    /// After a member's agent or model changed: every open deliverable of its team that nobody is working (nothing running,
    /// queued or waiting for a wake, not waiting on the person's answer) gets one instruction for its Manager naming the
    /// change, in that deliverable, so a stop on the old agent (usage limit, failed runs) resumes without a new deliverable.
    /// A deliverable already holding an unstarted wake for the Manager is not woken twice (a bulk change makes one wake).
    /// The number woken.
    /// </summary>
    public Task<int> WakeStoppedDeliverablesAsync(string team, string change, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var teamId = TeamId(team);
            var manager = _store.TeamMembers(teamId).SingleOrDefault(m => m.Role == MemberRole.Manager);
            if (manager is null) return 0;
            var woken = 0;
            foreach (var correlation in _store.OpenDeliverablesOf(team))
            {
                if (_store.Find(correlation) is { } root && root.Source.StartsWith(TriggerSourcePrefix, StringComparison.Ordinal)) continue;
                var thread = _store.Deliverable(correlation);
                if (thread.Count == 0) continue;
                if (thread.Any(q => q.Type == MessageTypes.NeedsDecision && !DecisionAnswers.IsAnswered(q, thread))) continue;
                if (Busy(manager, correlation, watcher: null).Count != 0) continue;
                if (_store.Pending(manager.Qualified).Any(p => p.Correlation == correlation && !p.Started)) continue;
                if (_store.OpenWakes(correlation) != 0) continue;
                var text = $"The person changed the team's agents: {change}. This deliverable was open and nobody was working it, so it " +
                    "is woken here (no new deliverable). Look at everything under this thread (deliverable_show), then carry on from where it " +
                    "stopped, declare it complete with deliverable_complete, or say why it should stop (blocked or needs_decision).";
                _store.Append(new NewMessage(MessageTypes.Instruction(manager),
                    BatchText.InstructionPayload(text, new JsonObject { [AgentChangeWakeMarker] = true }), MessageTypes.HostSource, thread[^1].Seq));
                Log($"deliverable {correlation}: woke {manager.Qualified} after an agent change ({change})");
                woken++;
            }
            if (woken > 0) Signal();
            return woken;
        }, ct);

    private static string ChangeText(string member, Agents.Profiles.AgentSetting before, Agents.Profiles.AgentSetting after) =>
        $"{member} moved from {Describe(before)} to {Describe(after)}";

    private static string Describe(Agents.Profiles.AgentSetting s) => string.IsNullOrEmpty(s.Model) ? s.Agent : $"{s.Agent} ({s.Model})";

    /// <summary>
    /// Cards belong to their backlog item wherever the work happens: when a deliverable is declared complete, every other open
    /// deliverable that was dispatched as the item of one of its cards, whose cards are now all Done (those of the declared deliverable
    /// count as done with it), is completed too, citing where the work landed. Nothing is left open as a duplicate. Under the gate.
    /// </summary>
    private void CompleteItemDeliverablesOf(long landedIn)
    {
        if (Board?.Store is not { } board) return;
        var landedCards = board.CardsOfDeliverable(landedIn);
        foreach (var itemId in landedCards.Select(c => Yawble.Core.Board.BoardStore.ItemId(c.Item)).Where(i => i is not null).Select(i => i!.Value).Distinct())
        {
            if (board.Item(itemId) is not { DispatchedDeliverable: { } own } item || own == landedIn) continue;
            if (_store.DeliverableEnded(own) || RunsWorking(own).Count != 0) continue;
            var cards = board.CardsOfItem(itemId);
            if (cards.Any(c => c.Lane != Yawble.Core.Board.Lanes.Done && c.Deliverable != landedIn)) continue;
            var text = $"{item.Label} was completed under deliverable {landedIn}: its card(s) {string.Join(", ", cards.Select(c => c.Id))} landed there, so this deliverable ends with it.";
            _store.InTransaction(() =>
            {
                _store.CancelWakes(own);
                _store.DropQueuedWorkOf(own);
                return Publish(new NewMessage(MessageTypes.DeliverableCompleted,
                    JsonSerializer.Serialize(new { delivered = text, declaredBy = "Yawble", landedIn, item = item.Label }),
                    MessageTypes.HostSource, own));
            });
            Log($"deliverable {own}: completed with {item.Label}, whose cards landed in deliverable {landedIn}");
        }
    }

    /// <summary>The refusal text for a declaration (see <see cref="CompletionGate.Problem"/>); null when it may go through. Under the gate.</summary>
    private string? CompletionProblem(long correlation, string delivered)
    {
        var board = Board?.Store;
        var item = board?.ItemDispatchedAs(correlation);
        var notDone = item is null ? [] : board!.CardsOfItem(item.Id)
            .Where(c => c.Lane != Yawble.Core.Board.Lanes.Done).Select(c => (c.Id, c.Title, c.Lane)).ToList();
        return CompletionGate.Problem(item?.Label, notDone, delivered);
    }
}
