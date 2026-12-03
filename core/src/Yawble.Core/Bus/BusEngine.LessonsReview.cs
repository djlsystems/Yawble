using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Skills;

namespace Yawble.Core.Bus;

/// <summary>
/// The Manager's lessons review: once a week at most, a look at all of the team's lessons (team_retros and its topics)
/// against the repository as it is now. A retrospective adds lessons under the size cap; the review is where a lesson
/// is checked for still being true, merged, given back its reason, or moved to a topic. It is queued after the Manager
/// writes lessons, when the last review (or, before the first, the team's first lessons) is at least
/// <see cref="ReviewEvery"/> old, so a team that keeps no lessons is never asked. Like a retro item it is the lowest
/// priority there is, it is its own deliverable rooted by the app, and its completion queues no retrospective.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The review item's payload marker: the team it is for.</summary>
    public const string LessonsReviewMarker = "lessonsReview";

    public static readonly TimeSpan ReviewEvery = TimeSpan.FromDays(7);

    public const string LessonsReviewText =
        "Review your team's lessons against the repository as it is now (skills_get lessons-review). Change nothing but the lessons.";

    /// <summary>After a lessons write by the Manager: a review item when one is due. Never fails the write: a problem is logged.</summary>
    private async Task QueueLessonsReviewAsync(MemberRef manager, CancellationToken ct)
    {
        if (!_options.Retros || _options.Skills is not { } catalog || manager.Role != MemberRole.Manager) return;
        try
        {
            // The team's first lessons, when it has never been reviewed: the oldest kept version (100 are kept).
            var first = catalog.Versions(manager.TeamId, TeamRetros.Name).LastOrDefault()?.WrittenAt;
            await WithGate(() =>
            {
                var now = _store.Clock.GetUtcNow();
                var since = _store.LastLessonsReview(manager.TeamId)
                    ?? (first is null ? null : DateTimeOffset.Parse(first, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                if (since is null || now - since < ReviewEvery) return;
                Publish(new NewMessage(MessageTypes.Instruction(manager),
                    BatchText.InstructionPayload(LessonsReviewText, new JsonObject { [LessonsReviewMarker] = manager.TeamId }), MessageTypes.HostSource));
                Log($"team {manager.Team}: lessons review queued for {manager.Qualified}");
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"team {manager.Team}: could not queue its lessons review: {e.Message}");
        }
    }
}
