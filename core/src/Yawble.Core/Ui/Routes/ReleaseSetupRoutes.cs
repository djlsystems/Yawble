using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The release computer setup as the window reads it: the one plan the Concierge's release_computer_setup would show
/// for a team on this computer. Reading it changes nothing; the setup itself is the Concierge's, approved by the person.
/// </summary>
internal sealed class ReleaseSetupRoutes
{
    /// <summary>The plan for a team (and repository); null: not available in this core.</summary>
    public Func<long, string?, CancellationToken, Task<JsonNode?>>? Preview { get; set; }

    internal void Register(RouteTable routes)
    {
        // teams.releaseSetupPreview { teamId, repo? } -> { platform, team, plan, nothingToChange, steps: [{ title, inPlace }] }.
        routes.Read("teams.releaseSetupPreview", async (p, ct) =>
            await (Preview ?? throw new RpcException("unavailable", "setting up a release computer is not available on this computer"))(p.Long("teamId"), p.OptText("repo"), ct));
    }
}
