using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Tasks;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The release setup checklists in Needs you (<see cref="ReleaseSetupChecklist"/>): the list, "Check again" (runs the
/// team's release-&lt;platform&gt;-check host task, with the person's approval as for any program), and the release
/// script's line action (git_checkout_update on the check task's checkout, then the check again).
/// </summary>
internal sealed class ReleaseRoutes(BusEngine bus)
{
    internal void Register(RouteTable routes)
    {
        // [{ teamId, team, platform, state, lines: [{ state: ok|fail|other, what, text, action }], source, result, runId, exitCode, askId, at, open, task }]:
        // the open ones, newest first (all: also the closed ones).
        routes.Read("teams.releaseChecklists", (p, ct) =>
            S(Checklist().Entries(p.OptLong("teamId"), p.Flag("all"))));
        // Answers at once with the entry as it stands; the check's result arrives as the entry's change (overview.changed).
        routes.Change("teams.releaseCheckAgain", (p, ct) =>
            S(Checklist().CheckAgain(p.Long("teamId"), p.Str("platform"))));
        routes.Change("teams.releaseUpdateCheckout", async (p, ct) =>
        {
            var teamId = p.Long("teamId");
            var platform = ReleaseSetupChecklist.PlatformOf(p.Str("platform"));
            var message = await Checklist().UpdateCheckoutAsync(teamId, platform, ct);
            return new JsonObject { ["message"] = message, ["entry"] = S(Checklist().Entry(teamId, platform)) };
        });
    }

    private ReleaseSetupChecklist Checklist() =>
        bus.ReleaseChecklist ?? throw new RpcException("unavailable", "release setup checklists need team repositories and host tasks on this computer");
}
