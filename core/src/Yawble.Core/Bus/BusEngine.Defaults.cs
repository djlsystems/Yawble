using System.Text.Json;
using Yawble.Core.Teams;
using static Yawble.Core.Bus.HiringRules;

namespace Yawble.Core.Bus;

/// <summary>The Manager a new team starts with (Settings > Teams).</summary>
public sealed record ManagerDefault(string Name, string Cli);

/// <summary>An optional member for new teams: ticked (<paramref name="OnNewTeams"/>) rows start in the New Team list.</summary>
public sealed record MemberDefault(string Name, string Cli, bool OnNewTeams);

/// <summary>Settings > Teams as saved: the default agents, the member-name list and its country, and how many list names a member uses.</summary>
public sealed record TeamDefaults(ManagerDefault Manager, IReadOnlyList<MemberDefault> Members, IReadOnlyList<string> MemberNames,
    string Country, IReadOnlyList<NameCountry> Countries, int UsedCount)
{
    /// <summary>The hire list new teams start from (role, agent, model); empty: new teams hire any agent.</summary>
    public IReadOnlyList<HireListRow> HireList { get; init; } = [];
}

/// <summary>What teams.setDefaults saved, and the member-name lines it left out.</summary>
public sealed record TeamDefaultsSaved(TeamDefaults Saved, IReadOnlyList<RejectedName> Rejected);

/// <summary>A new team's agents after the defaults and the member-name list: the Manager, then each member's full name and agent.</summary>
/// <see cref="MemberRoles"/> is each member's role (null: none), in the order of <see cref="Members"/>; <see cref="HireList"/> the team's hire list.
public sealed record NewTeamPlan(string ManagerName, string ManagerCli, IReadOnlyList<(string Name, string Cli)> Members)
{
    public IReadOnlyList<string?> MemberRoles { get; init; } = [];
    public IReadOnlyList<HireListRow> HireList { get; init; } = [];
}

/// <summary>
/// The person's saved defaults (0046 app_defaults): the Concierge's default agent, and for teams the default Manager,
/// optional members and the member-name list new members' first names are picked from. The defaults apply to every
/// way a team is made; a caller that gives its own Manager, agent or members uses those.
/// </summary>
public sealed partial class BusEngine
{
    public const string DefaultAgentKey = "concierge.defaultAgent", ManagerKey = "teams.manager", MembersKey = "teams.members",
        MemberNamesKey = "teams.memberNames", CountryKey = "teams.country";

    /// <summary>The saved defaults and the rules of a hire, asked under the gate.</summary>
    private readonly HiringRules _hiring;

    /// <summary>The picker's random numbers (a test sets a seeded one).</summary>
    public Random NameRandom { get; set; } = Random.Shared;

    /// <summary>Generate's run (Settings > Teams): the Concierge's default agent asked once for popular first names of a country (set by the app).</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<string>>>? NameGenerator { get; set; }

    /// <summary>The agent the computer policy names as the default: the Manager of a new team when no choice is saved (never replaces one).</summary>
    public Func<string?>? PolicyDefaultAgent { get => _hiring.PolicyDefaultAgent; set => _hiring.PolicyDefaultAgent = value; }

    // ---------------------------------------------------------------- the Concierge

    /// <summary>The saved default agent for new Concierge conversations; null = the first available on this computer.</summary>
    public Task<string?> ConciergeDefaultAgentAsync(CancellationToken ct = default) =>
        WithGate(() => _hiring.Read<string>(DefaultAgentKey), ct);

    public const string ConciergeModelKey = "concierge.model";

    public Task<(string? Agent, string? Model)> ConciergeSelectionAsync(CancellationToken ct = default) =>
        WithGate(() => (_hiring.Read<string>(DefaultAgentKey), _hiring.Read<string>(ConciergeModelKey)), ct);

    public Task SetConciergeSelectionAsync(bool setAgent, string? agent, bool setModel, string? model, CancellationToken ct = default) =>
        WithGate(() => _store.InTransaction(() =>
        {
            if (setAgent) _store.SetAppDefault(DefaultAgentKey, agent is null ? null : JsonSerializer.Serialize(agent, DefaultsJson));
            if (setModel) _store.SetAppDefault(ConciergeModelKey, model is null ? null : JsonSerializer.Serialize(model, DefaultsJson));
            return true;
        }), ct);

    /// <summary>Saves the Concierge's default agent (null or empty: the first available). Refused for a name that is no agent.</summary>
    public Task<string?> SetConciergeDefaultAgentAsync(string? agent, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var stored = string.IsNullOrWhiteSpace(agent) ? null : CheckCli(agent.Trim());
            _store.SetAppDefault(DefaultAgentKey, stored is null ? null : JsonSerializer.Serialize(stored, DefaultsJson));
            return stored;
        }, ct);

    // ---------------------------------------------------------------- teams

    public Task<TeamDefaults> TeamDefaultsAsync(CancellationToken ct = default) => WithGate(_hiring.ReadTeamDefaults, ct);

    /// <summary>
    /// Saves Settings > Teams. A part left null keeps what is saved. The name text is cleaned
    /// (<see cref="MemberNameList.Clean(string?)"/>): the lines it rejects are returned and not saved.
    /// </summary>
    public Task<TeamDefaultsSaved> SetTeamDefaultsAsync(ManagerDefault? manager, IReadOnlyList<MemberDefault>? members, string? memberNamesText,
        string? country, CancellationToken ct = default, IReadOnlyList<HireListRow>? hireList = null) =>
        WithGate(() => _store.InTransaction(() =>
        {
            if (hireList is not null) _store.SetAppDefault(HireListKey, JsonSerializer.Serialize(_hiring.CheckHireList(hireList), DefaultsJson));
            IReadOnlyList<RejectedName> rejected = [];
            if (manager is not null)
            {
                var name = CheckDefaultName(manager.Name, "the Manager");
                _store.SetAppDefault(ManagerKey, JsonSerializer.Serialize(new ManagerDefault(name, CheckCli(manager.Cli)), DefaultsJson));
            }
            if (members is not null)
            {
                var rows = members.Select(m => new MemberDefault(CheckDefaultName(m.Name, "a member"), CheckCli(m.Cli), m.OnNewTeams)).ToList();
                // Rows with a job word alone each get their own name at team creation; names used as typed must differ.
                var roleNames = _store.Roles().Select(r => r.Name).ToList();
                var repeat = rows.Where(r => !MemberNameList.IsNewTeamJobWord(r.Name, roleNames))
                    .GroupBy(r => MemberNames.IdFor(r.Name), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
                if (repeat is not null) throw new BusRefusal("exists", $"two default members have the same name '{repeat.First().Name}'");
                _store.SetAppDefault(MembersKey, JsonSerializer.Serialize(rows, DefaultsJson));
            }
            if (memberNamesText is not null)
            {
                var (names, bad) = MemberNameList.Clean(memberNamesText);
                rejected = bad;
                _store.SetAppDefault(MemberNamesKey, JsonSerializer.Serialize(names, DefaultsJson));
            }
            if (country is not null)
            {
                var known = MemberNameList.Country(country) ?? throw new BusRefusal("bad_country", $"'{country}' is not a country of the list");
                _store.SetAppDefault(CountryKey, JsonSerializer.Serialize(known.Code, DefaultsJson));
            }
            return new TeamDefaultsSaved(_hiring.ReadTeamDefaults(), rejected);
        }), ct);

    // ---------------------------------------------------------------- first names

    /// <summary>
    /// A new team's agents: the caller's own Manager name, agent and members where given, the saved defaults where not
    /// (the Manager, and the member rows ticked "On new teams"). A member name that is a job word alone
    /// (<see cref="MemberNameList.IsNewTeamJobWord"/>) gets a free first name from the list, or, when none is free, is the job
    /// word itself, then the job word and a number ("Reviewer 2"): the list never stops a team. Any other name is used as
    /// typed and checked only against the new team's own names, the Manager's included.
    /// </summary>
    /// <remarks>
    /// <paramref name="roles"/> gives each of <paramref name="members"/> its role (by index; null or blank: none): a row with a
    /// role and no name is named for the role, and with no agent runs on the role's suggested one. <paramref name="hireList"/>
    /// is the team's hire list; null: the default hire list (Settings > Teams).
    ///
    /// A row that cannot be used (bad_name, exists, no_such_role) is refused here, before anything is made. The New team
    /// dialog shows the refusal at its row, so for a row of <paramref name="members"/> the message starts "Member &lt;n&gt;: ",
    /// n being its position from 1; for a saved default member it names the member and Settings > Teams.
    /// </remarks>
    public Task<NewTeamPlan> PlanNewTeamAsync(string? managerName, string? managerCli, IReadOnlyList<(string Name, string? Cli)>? members,
        CancellationToken ct = default, IReadOnlyList<string?>? roles = null, IReadOnlyList<HireListRow>? hireList = null) =>
        WithGate(() =>
        {
            var defaults = _hiring.ReadTeamDefaults();
            var manager = string.IsNullOrWhiteSpace(managerName) ? defaults.Manager.Name : managerName.Trim();
            var cli = string.IsNullOrWhiteSpace(managerCli) ? defaults.Manager.Cli : managerCli.Trim();
            var rows = members ?? defaults.Members.Where(m => m.OnNewTeams).Select(m => (m.Name, (string?)m.Cli)).ToList();
            var catalog = _store.Roles();
            var roleNames = catalog.Select(r => r.Name).ToList();
            BusRefusal Refused(int row, string code, string why) => new(code, members is not null
                ? $"Member {row + 1}: {why}"
                : $"the default member '{rows[row].Name}' cannot be added: {why}. Change it in Settings > Teams.");

            // The names used as typed come first, whatever their row: a name the app makes must avoid all of them.
            var names = new NewTeamNames(manager);
            var planned = new List<(string Name, string Cli)>();
            var plannedRoles = new List<string?>();
            for (var i = 0; i < rows.Count; i++)
            {
                var asked = members is not null && roles is not null && i < roles.Count ? roles[i]?.Trim() : null;
                var role = string.IsNullOrEmpty(asked) ? null
                    : catalog.FirstOrDefault(r => string.Equals(r.Name, asked, StringComparison.OrdinalIgnoreCase))
                        ?? throw Refused(i, "no_such_role", $"'{asked}' is not a role ({string.Join(", ", roleNames)})");
                var name = (rows[i].Name ?? "").Trim();
                if (name.Length == 0 && role is not null) name = role.Name;
                try { MemberNames.IdFor(name); }
                catch (ArgumentException e) { throw Refused(i, "bad_name", e.Message); }
                if (!MemberNameList.IsNewTeamJobWord(name, roleNames) && !names.TryAdd(name))
                    throw Refused(i, "exists", $"another agent of the new team is already named '{name}'");
                planned.Add((name, !string.IsNullOrWhiteSpace(rows[i].Cli) ? rows[i].Cli!.Trim() : role?.Agent ?? "claude"));
                plannedRoles.Add(role?.Name);
            }
            for (var i = 0; i < planned.Count; i++)
                if (MemberNameList.IsNewTeamJobWord(planned[i].Name, roleNames))
                    planned[i] = (_hiring.NameForJob(planned[i].Name, names), planned[i].Cli);
            return new NewTeamPlan(manager, cli, planned)
            {
                MemberRoles = plannedRoles,
                // A default row whose role or agent has gone since it was saved is left out rather than refusing the team.
                HireList = hireList is not null ? _hiring.CheckHireList(hireList) : _hiring.UsableDefaultHireList(defaults.HireList),
            };
        }, ct);

    /// <summary>
    /// Makes the planned team: its Manager, its hire list, then its members (team_create in the change log). All or
    /// nothing: when anything after the team's row throws (a member refused, the hire list, a cancel) the half-made team
    /// is deleted again and the exception goes on, so a caller that never got the team's id has nothing to clean up in
    /// the database (backlog.dispatchNew, teams.create). <paramref name="folder"/>: the team's folder name as chosen
    /// before anything was made (<see cref="PickNewTeamFolderAsync"/>); null: picked with the row.
    /// </summary>
    public async Task<long> CreatePlannedTeamAsync(string name, NewTeamPlan plan, string? repoPath, CancellationToken ct = default, string? key = null, string? folder = null)
    {
        name = TeamNames.Normalize(name);
        var teamId = await CreateTeamRowAsync(name, plan.ManagerName, plan.ManagerCli, repoPath, ct, key, folder);
        try
        {
            await RecordRepoAtCreationAsync(teamId, name, repoPath, ct);
            if (plan.HireList.Count > 0) await WithGate(() => _store.InTransaction(() => { _store.SetHireList(teamId, plan.HireList); return true; }), ct);
            for (var i = 0; i < plan.Members.Count; i++)
            {
                var (memberName, cli) = plan.Members[i];
                var role = i < plan.MemberRoles.Count ? plan.MemberRoles[i] : null;
                if (role is null) await AddMemberAsync(teamId, memberName, cli, ct, Agents.Profiles.AgentChangeLog.HowTeamCreate);
                else await AddMemberAsRoleAsync(teamId, memberName, cli, role, ct);
            }
        }
        catch (Exception e)
        {
            Log($"team {name.Trim()}: not made whole ({e.Message}); deleting it again");
            try
            {
                foreach (var left in await DeleteTeamAsync(name.Trim(), CancellationToken.None)) Log($"team {name.Trim()}: left on disk: {left}");
            }
            catch (Exception d) { Log($"team {name.Trim()}: the half-made team could not be deleted ({d.Message}); delete it by hand"); }
            throw;
        }
        return teamId;
    }

    /// <summary>A New team row with a role: the member gets the role and its job as its standing job.</summary>
    private async Task AddMemberAsRoleAsync(long teamId, string name, string cli, string role, CancellationToken ct)
    {
        var added = await AddMemberCoreAsync(teamId, name, cli, ct);
        var row = await WithGate(() => _store.InTransaction(() =>
        {
            _store.SetHireRole(added.Id, role);
            if (_store.Role(role)?.Job is { Length: > 0 } job) _store.UpdateMember(added.Id, added.Cli, job, added.Model, added.Credential);
            return _store.MemberRows(memberId: added.Id).Single();
        }), ct);
        LogFirstAgent(row, Agents.Profiles.AgentChangeLog.HowTeamCreate);
    }
}
