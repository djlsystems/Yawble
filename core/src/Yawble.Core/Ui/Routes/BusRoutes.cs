using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// What several areas of the screens' routes read from the bus: a team's name by its id, a member by its id, and the
/// person's instruction to a team's Manager.
/// </summary>
internal abstract class BusRoutes(BusEngine bus)
{
    protected readonly BusEngine bus = bus;

    protected async Task<MemberRow> MemberAsync(long memberId, CancellationToken ct) =>
        await bus.MemberAsync(memberId, ct) ?? throw new RpcException("no_such_member", $"there is no member {memberId}");

    protected async Task<JsonNode?> TellManagerAsync(long teamId, string text, CancellationToken ct,
        IReadOnlyList<(string Name, byte[] Bytes)>? images = null, long? deliverableId = null)
    {
        images ??= [];
        if (string.IsNullOrWhiteSpace(text) && images.Count > 0) text = images.Count == 1 ? "Look at this image." : "Look at these images.";
        if (string.IsNullOrWhiteSpace(text)) throw new RpcException("empty", "write the instruction");
        var manager = (await bus.AgentCardsAsync(teamId, ct)).Select(c => c.Member).SingleOrDefault(m => m.Role == "manager")
            ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        if (images.Count > 0)
        {
            // The team's documents: every member of the team can read them (YAWBLE_TEAM_DOCS), and the person sees them there.
            var repos = bus.Repos ?? throw new RpcException("unavailable", "images need the app's data folder");
            text = Attachments.WithImages(text, Attachments.Save(Path.Combine(repos.TeamRoot(manager.Team), Teams.TeamDocuments.Folder), images));
        }
        var message = deliverableId is { } open
            ? await bus.PersonTellOpenDeliverableAsync(manager.Team, manager.Name, text.Trim(), open, ct)
            : await bus.PersonTellAsync(manager.Team, manager.Name, text.Trim(), null, ct);
        return new JsonObject { ["seq"] = message.Seq, ["deliverable"] = message.CorrelationId };
    }

    protected async Task<string> TeamNameOf(long teamId, CancellationToken ct) =>
        (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId)?.Name ?? throw new RpcException("no_such_team", $"there is no team {teamId}");

    /// <summary>The same name for a call a screen polls: read without the bus gate.</summary>
    protected async Task<string> ScreenTeamNameOf(long teamId, CancellationToken ct) =>
        (await bus.TeamsForScreenAsync(ct)).SingleOrDefault(t => t.Id == teamId)?.Name ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
}
