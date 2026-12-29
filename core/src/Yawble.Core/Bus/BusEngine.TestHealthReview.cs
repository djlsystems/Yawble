using System.Text.Json.Nodes;
using Yawble.Core.Tasks;

namespace Yawble.Core.Bus;

/// <summary>
/// The Manager's test-health review: a routine look at the team's test runs (test_runs) for tests that fail by turns,
/// runs that take long, suites that are never run and runs repeated for nothing. It is queued when a deliverable is
/// declared complete and either <see cref="BusOptions.TestHealthReviewEvery"/> deliverables have been completed since
/// the last review, or a week has passed since it (or, before the first, since the team's first completed deliverable)
/// and the team completed a deliverable in that week. A team with no test run record is never asked, and only one review
/// stands open at a time. Like the lessons review it is the lowest priority there is, it is its own deliverable rooted by
/// the app, and its completion queues no retrospective.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The review item's payload marker: the team it is for.</summary>
    public const string TestHealthReviewMarker = "testHealthReview";

    /// <summary>How many completed deliverables bring a review, when the options say nothing else.</summary>
    public const int DefaultTestHealthReviewEvery = 10;

    public static readonly TimeSpan TestHealthReviewWeek = TimeSpan.FromDays(7);

    public const string TestHealthReviewText =
        "Review your team's test runs (skills_get test-health-review). Change no code: write the report; file a backlog item only for a real fault.";

    /// <summary>After a deliverable_complete: a review item when one is due. Never fails the declaration: a problem is logged.</summary>
    internal async Task QueueTestHealthReviewAsync(long teamId, CancellationToken ct)
    {
        if (!_options.Retros) return;
        try
        {
            var hasRuns = (_options.HasTestRuns ?? HasTestRunRecords)(teamId);
            await WithGate(() =>
            {
                if (!hasRuns || _store.OpenTestHealthReview(teamId)) return;
                if (_store.TeamMembers(teamId).SingleOrDefault(m => m.Role == MemberRole.Manager) is not { } manager) return;
                var now = _store.Clock.GetUtcNow();
                var last = _store.LastTestHealthReviewItem(teamId);
                var completed = _store.CompletedDeliverablesSince(teamId, last?.Seq ?? 0);
                if (completed.Count == 0) return;
                var every = Math.Max(1, _options.TestHealthReviewEvery);
                var weekly = now - (last?.At ?? completed.Min()) >= TestHealthReviewWeek && completed.Any(at => now - at <= TestHealthReviewWeek);
                if (completed.Count < every && !weekly) return;
                Publish(new NewMessage(MessageTypes.Instruction(manager),
                    BatchText.InstructionPayload(TestHealthReviewText, new JsonObject { [TestHealthReviewMarker] = teamId }), MessageTypes.HostSource));
                Log($"team {manager.Team}: test-health review queued for {manager.Qualified}");
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"team {teamId}: could not queue its test-health review: {e.Message}");
        }
    }

    /// <summary>Whether the host has a run record of this team (what test_runs would list).</summary>
    private bool HasTestRunRecords(long teamId) =>
        Integrations?.HostTasks?.Service.Store.RunRecords(new RunRecordFilter(TeamId: teamId), 1).Count > 0;
}
