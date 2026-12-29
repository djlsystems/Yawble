using System.Text.Json;
using Yawble.Core.Agents.Profiles;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Yawble.Core.Bus.HiringRules;

namespace Yawble.Core.Bus;

/// <summary>
/// A row of a team's hire list as Team settings shows it: the role, its job, and the agent and model a hire of it runs
/// with; its count or ratio (0083, see <see cref="HireListRow"/>) only when set.
/// </summary>
public sealed record HireListEntry(string Role, string Job, string Agent, string? Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Count = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RatioOf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RatioEvery = null);

/// <summary>
/// A row of the hiring tool: a role the Manager may hire, its description, agent and model, whether the agent can run
/// now, and the row's setting ("count: 2", "1 per 3 Developer"; left out when the row has none). A row whose role is not on
/// this computer (<paramref name="RoleMissing"/>, never written) has what to do about it as its description.
/// </summary>
public sealed record HiringRow(string Role, string Description, string Agent, string? Model, bool Ready, string Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Setting = null, [property: JsonIgnore] bool RoleMissing = false);

/// <summary>A member the Manager already has, as the hiring tool shows it when new hiring is off.</summary>
public sealed record HiringMember(string Name, string Role, string Agent, string Model, string State);

/// <summary>What the hiring tool offers: the team's hire list with each agent's readiness, every agent's readiness, and its hiring setting.</summary>
public sealed record HiringOffer(IReadOnlyList<HiringRow> HireList, IReadOnlyList<AgentChoice> Agents, bool On = true,
    IReadOnlyList<HiringMember>? Members = null);

/// <summary>
/// The role catalog (Settings > Teams > Roles) and each team's hire list (0059): which roles its Manager may hire, each
/// with the agent and model a hire of it runs with. An empty hire list keeps hiring open: any agent, free job text.
/// </summary>
public sealed partial class BusEngine
{
    public const string HireListKey = "teams.hireList";

    public Task<IReadOnlyList<RoleRow>> RolesAsync(CancellationToken ct = default) => WithGate(() => _store.Roles(), ct);

    /// <summary>
    /// Adds a role, or edits the one named <paramref name="originalName"/> (a rename follows into every hire list and onto
    /// the members hired as it). The name is one word; the job is required; the agent must be one.
    /// </summary>
    public Task<RoleRow> SaveRoleAsync(RoleRow role, string? originalName, CancellationToken ct = default) =>
        WithGate(() => _store.InTransaction(() =>
        {
            var name = CheckRoleName(role.Name);
            var job = (role.Job ?? "").Trim();
            if (job.Length == 0) throw new BusRefusal("bad_role", $"the role {name} needs a job description");
            var saved = new RoleRow(name, job, CheckCli((role.Agent ?? "").Trim()), string.IsNullOrWhiteSpace(role.Model) ? null : role.Model.Trim());
            var original = string.IsNullOrWhiteSpace(originalName) ? null : originalName.Trim();
            if (original is not null && _store.Role(original) is null) throw new BusRefusal("no_such_role", $"there is no role {original}");
            if ((original is null || !string.Equals(original, name, StringComparison.OrdinalIgnoreCase)) && _store.Role(name) is not null)
                throw new BusRefusal("exists", $"there is already a role {name}");
            _store.SaveRole(saved, original is null ? null : _store.Role(original)!.Name);
            _hiring.RenameInDefaultHireList(original, name);
            return saved;
        }), ct);

    /// <summary>Removes a role; refused while a team's hire list (or the default hire list) uses it, naming them.</summary>
    public Task RemoveRoleAsync(string name, CancellationToken ct = default) =>
        WithGate(() => _store.InTransaction(() =>
        {
            var role = _store.Role((name ?? "").Trim()) ?? throw new BusRefusal("no_such_role", $"there is no role {name}");
            var teams = _store.TeamsUsingRole(role.Name);
            if (teams.Count > 0)
                throw new BusRefusal("in_use", $"Role {role.Name} is used by the hire list of: {string.Join(", ", teams)}");
            if (_hiring.DefaultHireList().Any(r => string.Equals(r.Role, role.Name, StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("in_use", $"Role {role.Name} is used by the default hire list in Settings > Teams");
            _store.DeleteRole(role.Name);
            return true;
        }), ct);

    // ---------------------------------------------------------------- the hire list

    /// <summary>The team's hire list, each row with its role's job.</summary>
    public Task<IReadOnlyList<HireListEntry>> HireListAsync(long teamId, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (_store.Team(teamId) is null) throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            return (IReadOnlyList<HireListEntry>)_store.HireList(teamId)
                .Select(r => new HireListEntry(r.Role, _store.Role(r.Role)?.Job ?? "", r.Agent, r.Model, r.Count, r.RatioOf, r.RatioEvery)).ToList();
        }, ct);

    /// <summary>Replaces the team's hire list (Team settings > Hiring); an empty list opens hiring to any agent again.</summary>
    public async Task<IReadOnlyList<HireListEntry>> SetHireListAsync(long teamId, IReadOnlyList<HireListRow> rows, CancellationToken ct = default)
    {
        await WithGate(() => _store.InTransaction(() =>
        {
            if (_store.Team(teamId) is null) throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            _store.SetHireList(teamId, _hiring.CheckHireList(rows));
            return true;
        }), ct);
        return await HireListAsync(teamId, ct);
    }

    // ---------------------------------------------------------------- hiring

    /// <summary>What the Manager may hire: the team's hire list with each row's agent readiness, and every agent's readiness.</summary>
    internal async Task<HiringOffer> HiringOfferAsync(RunContext run, CancellationToken ct)
    {
        // The rows are looked up in every agent (a row that already names a not-offered agent keeps its readiness); the agents
        // listed are only the ones offered.
        var lookup = await HiringLookupAsync(ct);
        var agents = (IReadOnlyList<AgentChoice>)[.. lookup.Where(c => AgentResolver.RunsOfferedCli(c.Cli))];
        var snapshot = await WithGate(() =>
        {
            var list = _store.HireList(run.Member.TeamId).Select(r => (Row: r, Job: _store.Role(r.Role)?.Job)).ToList();
            var existing = _store.MemberRows(run.Member.TeamId).Where(m => m.Role != "manager").ToList();
            var states = TeamStatus(run.Member.TeamId).ToDictionary(m => m.Name, m => m.State, StringComparer.OrdinalIgnoreCase);
            return (List: list, On: _store.TeamAllowsHiring(run.Member.TeamId), Existing: existing, States: states);
        }, ct);
        var rows = snapshot.List.Select(x =>
        {
            var ready = lookup.FirstOrDefault(a => string.Equals(a.Cli, x.Row.Agent, StringComparison.OrdinalIgnoreCase));
            return new HiringRow(x.Row.Role, x.Job ?? RoleMissingText(x.Row.Role), x.Row.Agent, x.Row.Model, ready?.Ready ?? false, ready?.Detail ?? "not an agent on this computer",
                x.Row.Setting, RoleMissing: x.Job is null);
        }).ToList();
        var members = snapshot.Existing.Select(m => new HiringMember(m.Name, m.HireRole ?? m.Role, m.Cli, m.Model,
            snapshot.States.GetValueOrDefault(m.Name) ?? "idle")).ToList();
        return new HiringOffer(rows, agents, snapshot.On, members);
    }
}
