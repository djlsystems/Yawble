using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>A team's members: one member's row, adding one, changing its agent and instructions, and removing it.</summary>
internal sealed class MemberRoutes(BusEngine engine, TerminalHub terminals) : BusRoutes(engine)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("members.get", async (p, ct) => S(await MemberAsync(p.Long("memberId"), ct)));
        routes.Change("members.add", async (p, ct) => S(await bus.AddMemberAsync(p.Long("teamId"), p.Str("name"), p.Str("cli"), ct)));
        routes.Change("members.handOver", async (p, ct) => S(await bus.MemberHandOverAsync(p.Long("memberId"), ct)));
        routes.Change("members.remove", async (p, ct) => await RemoveMemberAsync(p.Long("memberId"), p.OptStr("handOverTo"), ct));
        routes.Change("members.update", async (p, ct) => S(await bus.UpdateMemberAsync(p.Long("memberId"), p.Str("cli"), p.OptStr("instructions") ?? "",
            p.OptStr("model") ?? "", p.OptStr("credential") ?? "default", ct, p.Flag("removeConflictingGrants"))));
    }

    private async Task<JsonNode?> RemoveMemberAsync(long memberId, string? handOverTo, CancellationToken ct)
    {
        if (terminals.IsLive(TerminalHub.MemberChannel(memberId)))
            throw new RpcException("running", "close the agent's interactive session first");
        var handOver = await bus.RemoveMemberAsync(memberId, ct, handOverTo);
        return new JsonObject { ["removed"] = memberId, ["handOver"] = S(handOver) };
    }
}
