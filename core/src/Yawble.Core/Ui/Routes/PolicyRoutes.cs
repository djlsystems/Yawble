using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The policy editors: the global policy, a member's override and loosen block with the policy that results, and a
/// team's network allow list and folder list.
/// </summary>
internal sealed class PolicyRoutes(BusEngine engine, PolicyStore policies, MemberLayouts layouts, long? machineMemoryMb, Func<Link.PolicyView?>? computerPolicy = null) : BusRoutes(engine)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("policy.getGlobal", (p, ct) => GlobalJson(policies.GetGlobal()));
        routes.Change("policy.saveGlobal", async (p, ct) => await SaveGlobalAsync(p, ct));
        routes.Read("policy.getMember", async (p, ct) => await MemberPolicyAsync(p.Long("memberId"), ct));
        routes.Change("policy.saveOverride", async (p, ct) => await SaveOverrideAsync(p, ct));
        routes.Read("policy.previewLoosen", async (p, ct) => await PreviewLoosenAsync(p, ct));
        routes.Change("policy.saveLoosen", async (p, ct) => await SaveLoosenAsync(p, ct));
        // The team's network allow list (0041): "Allow for this team" adds to it; the team's settings list it with Remove.
        routes.Read("policy.teamHosts", async (p, ct) => await TeamHostsAsync(p.Long("teamId"), ct));
        routes.Change("policy.removeTeamHost", async (p, ct) => await RemoveTeamHostAsync(p.Long("teamId"), p.Str("host"), ct));
        // The person adds a host to the team's list directly (yawble-companion's team_network_allow, after their click in the window).
        routes.Change("policy.addTeamHost", async (p, ct) => await AddTeamHostAsync(p.Long("teamId"), p.Str("host"), ct));
        // The team's folder list (0064): Team settings > Folders lists it, adds to it and removes from it; a folder
        // ask answered for the whole team adds to it too. Only the person adds or removes.
        routes.Read("policy.teamFolders", async (p, ct) => await TeamFoldersAsync(p.Long("teamId"), ct));
        routes.Change("policy.addTeamFolder", async (p, ct) => await AddTeamFolderAsync(p.Long("teamId"), p.Str("path"), p.Str("access"), ct));
        routes.Change("policy.removeTeamFolder", async (p, ct) => await RemoveTeamFolderAsync(p.Long("teamId"), p.Str("path"), ct));
        // The policy editors' check of each host typed: the floor's own rule, so the window never validates a second way.
        routes.Read("policy.checkHosts", (p, ct) => CheckHosts(p));
        // The organization's computer policy as this computer applied it (read-only here; it comes from the Cloud Link).
        routes.Read("policy.view", (p, ct) => computerPolicy?.Invoke()?.Describe() ?? Link.PolicyView.DescribeUnmanaged());
    }

    private async Task<JsonNode?> SaveGlobalAsync(RpcArgs p, CancellationToken ct)
    {
        var doc = p.Obj("policy");
        var policy = GlobalPolicy.Parse(doc.ToJsonString());
        if (RunMemoryBudget.Problem(policy.App.RunMemoryMb, MachineMb) is { } problem) throw new RpcException("bad_params", problem);
        policies.SaveGlobal(policy, layouts.Sample(await bus.AllMemberRowsAsync(ct)));
        // A raised app.maxConcurrentAgents admits the next queued entries now, not at the next admission.
        bus.Reschedule();
        return GlobalJson(policies.GetGlobal());
    }

    private long? _machineMb;

    /// <summary>This computer's memory in MB: the size the core was given, else read once (0: not known).</summary>
    private long MachineMb => _machineMb ??= machineMemoryMb is > 0 ? machineMemoryMb.Value : RunMemoryBudget.MachineMemoryMb();

    /// <summary>
    /// The global policy as the window reads it: the stored document, and in app.* the computed
    /// <c>runMemoryDefaultMb</c> (the default memory for agent runs, 60% of this computer) and <c>machineMemoryMb</c>
    /// (0 when not known). Both are ignored when the window sends the document back.
    /// </summary>
    private JsonObject GlobalJson(GlobalPolicy global)
    {
        var json = global.ToJson();
        var app = json["app"]!.AsObject();
        app["runMemoryDefaultMb"] = RunMemoryBudget.DefaultMb(MachineMb);
        app["machineMemoryMb"] = MachineMb;
        return json;
    }

    private async Task<JsonNode?> MemberPolicyAsync(long memberId, CancellationToken ct)
    {
        var member = await MemberAsync(memberId, ct);
        var everyone = await bus.AllMemberRowsAsync(ct);
        var layout = layouts.For(member, everyone);
        var stored = policies.GetMember(memberId);
        var merged = policies.Effective(memberId, layout);
        var e = merged.Policy;
        return new JsonObject
        {
            ["memberId"] = memberId,
            ["global"] = GlobalJson(policies.GetGlobal()),
            ["override"] = stored.Override.ToJson(),
            ["loosen"] = stored.Loosen.ToJson(),
            ["loosenSummary"] = S(stored.LoosenSummary),
            ["loosenApprovedAt"] = stored.LoosenApprovedAt?.ToString("O"),
            // The member's team's network allow list (policy.teamHosts has who added each and when).
            ["teamHosts"] = S(policies.TeamHostsOfMember(memberId)),
            // The member's team's folder list (policy.teamFolders has who added each and when).
            ["teamFolders"] = new JsonArray(policies.TeamFoldersOfMember(memberId).Select(f => (JsonNode?)new JsonObject
            {
                ["path"] = f.Path, ["access"] = f.Write ? Integrations.FolderAccess.ReadWrite : Integrations.FolderAccess.Read,
            }).ToArray()),
            ["effective"] = new JsonObject
            {
                ["readonly"] = S(e.Readonly),
                ["readwrite"] = S(e.Readwrite),
                ["denied"] = S(e.Denied),
                ["allowHosts"] = S(e.AllowHosts),
                ["compute"] = S(e.Compute),
                ["clipboard"] = e.Clipboard,
                ["loosened"] = S(e.Loosened),
                ["notes"] = S(e.Notes),
            },
            ["implicit"] = new JsonObject
            {
                ["readwrite"] = S(layout.ImplicitReadwrite),
                ["readonly"] = S(layout.ImplicitReadonly),
                ["denied"] = S(layout.ImplicitDenied),
            },
            ["widening"] = S(merged.Widening),
            ["violations"] = S(merged.Violations),
            // The one-line network summary ("model + bus + 2 hosts").
            ["net"] = PolicyBanner.Net(e),
            ["backend"] = PolicyBanner.Backend(layouts.Os),
            ["machineMemoryMb"] = MachineMb,
        };
    }

    private async Task<(MemberRow Member, RunLayout Layout, PolicyPatch Patch)> PatchArgs(RpcArgs p, string key, PatchKind kind, CancellationToken ct)
    {
        var member = await MemberAsync(p.Long("memberId"), ct);
        var layout = layouts.For(member, await bus.AllMemberRowsAsync(ct));
        var json = p.OptObj(key)?.ToJsonString();
        return (member, layout, PolicyPatch.Parse(json, kind));
    }

    private async Task<JsonNode?> SaveOverrideAsync(RpcArgs p, CancellationToken ct)
    {
        var (member, layout, patch) = await PatchArgs(p, "override", PatchKind.Override, ct);
        policies.SaveOverride(member.Id, patch, layout);
        return await MemberPolicyAsync(member.Id, ct);
    }

    private async Task<JsonNode?> PreviewLoosenAsync(RpcArgs p, CancellationToken ct)
    {
        var (member, layout, patch) = await PatchArgs(p, "loosen", PatchKind.Loosen, ct);
        return new JsonObject { ["loosened"] = S(policies.PreviewLoosen(member.Id, patch, layout)) };
    }

    /// <summary>policy.teamHosts {teamId}: { teamId, hosts: [{ host, addedBy, addedVia, addedAt }] }, oldest first.</summary>
    private async Task<JsonNode?> TeamHostsAsync(long teamId, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        return new JsonObject
        {
            ["teamId"] = teamId,
            ["hosts"] = new JsonArray(policies.TeamHosts(teamId).Select(h => (JsonNode?)new JsonObject
            {
                ["host"] = h.Host, ["addedBy"] = h.AddedBy, ["addedVia"] = h.AddedVia, ["addedAt"] = h.AddedAt,
            }).ToArray()),
        };
    }

    /// <summary>
    /// policy.checkHosts {hosts: [..]}: [{ host, problem }] in the order given, problem null when the entry may be on an
    /// allowHosts list (an exact host, or "*.example.com" over a registrable domain): <see cref="FloorRules.HostProblem"/>.
    /// </summary>
    internal static JsonArray CheckHosts(RpcArgs p)
    {
        var hosts = (p["hosts"] as JsonArray ?? throw new RpcException("bad_params", "hosts is required (a list of host names)"))
            .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Take(500).ToList();
        return new JsonArray(hosts.Select(h => (JsonNode?)new JsonObject { ["host"] = h, ["problem"] = FloorRules.HostProblem(h) }).ToArray());
    }

    /// <summary>
    /// policy.addTeamHost {teamId, host}: puts an exact host or a "*.example.com" domain on the team's list, checked against
    /// every member's run as "Allow for this team" is (NetworkAskService.AllowForTeamAsync); answers as policy.teamHosts.
    /// </summary>
    private async Task<JsonNode?> AddTeamHostAsync(long teamId, string host, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        var name = host.Trim().ToLowerInvariant();
        if (FloorRules.HostProblem(name) is { } problem) throw new RpcException("bad_params", $"'{name}' cannot be allowed: {problem}");
        var asks = bus.NetworkAsks ?? throw new RpcException("unavailable", "network allow lists are not available in this core");
        try { await asks.AllowForTeamAsync(teamId, name, ct); }
        catch (PolicyException e) { throw new RpcException("refused", string.Join("; ", e.Errors)); }
        return await TeamHostsAsync(teamId, ct);
    }

    /// <summary>policy.removeTeamHost {teamId, host}: takes it off the team's list (the dispatcher audits the call); answers as policy.teamHosts.</summary>
    private async Task<JsonNode?> RemoveTeamHostAsync(long teamId, string host, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        if (!policies.RemoveTeamHost(teamId, host))
            throw new RpcException("not_found", $"'{host.Trim()}' is not on this team's network allow list");
        return await TeamHostsAsync(teamId, ct);
    }

    private Integrations.FolderAskService TeamFolderService =>
        bus.FolderAsks ?? throw new RpcException("unavailable", "team folders are not available in this core");

    /// <summary>policy.teamFolders {teamId}: { teamId, folders: [{ path, access: read | readwrite, addedBy, addedVia, addedAt }] }, oldest first.</summary>
    private async Task<JsonNode?> TeamFoldersAsync(long teamId, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        return TeamFolderService.TeamFoldersJson(teamId);
    }

    /// <summary>
    /// policy.addTeamFolder {teamId, path, access: read | readwrite}: adds the folder to the team's list, or changes the
    /// access of one on it, for the person only; every member of the team has it from its next run. A refusal (code
    /// "policy_refused") lists every reason and writes nothing. Answers as policy.teamFolders.
    /// </summary>
    private async Task<JsonNode?> AddTeamFolderAsync(long teamId, string path, string access, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        try
        {
            return await TeamFolderService.AddTeamFolderAsync(teamId, path, access, ct);
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
    }

    /// <summary>policy.removeTeamFolder {teamId, path}: takes it off the team's list, for the person only (the dispatcher audits the call); answers as policy.teamFolders.</summary>
    private async Task<JsonNode?> RemoveTeamFolderAsync(long teamId, string path, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        try
        {
            return TeamFolderService.RemoveTeamFolder(teamId, path)
                ?? throw new RpcException("not_found", $"'{path.Trim()}' is not on this team's folder list");
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
    }

    private async Task<JsonNode?> SaveLoosenAsync(RpcArgs p, CancellationToken ct)
    {
        var (member, layout, patch) = await PatchArgs(p, "loosen", PatchKind.Loosen, ct);
        var confirmed = (p["confirmed"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").ToList();
        policies.SaveLoosen(member.Id, patch, layout, confirmed);
        return await MemberPolicyAsync(member.Id, ct);
    }
}
