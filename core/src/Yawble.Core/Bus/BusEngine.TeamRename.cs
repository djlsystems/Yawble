namespace Yawble.Core.Bus;

/// <summary>
/// Renaming a team (Settings > Team > Rename). The team keeps its id, key, uid, folder and branches; rows that link to it
/// by id find it under the new name, and what names it in text follows (<see cref="BusStore.RenameTeam"/>). Refused
/// while one of its members runs, has a terminal session or is being reset, or one of its host tasks runs: a run holds the
/// team's name from its start (its prompt, its tools' answers), so the rename waits until nothing of the team is running.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>
    /// Renames the team <paramref name="teamId"/> to <paramref name="newName"/> (trimmed). Refused: bad_name (empty or
    /// with a '/', the rule a new team's name follows), exists (another team has the name in any letter case), busy
    /// (something of the team is running, named), no_such_team. The same name in the same letter case changes nothing; a
    /// change of letter case alone is a rename. Returns the team's row as it is now.
    /// </summary>
    public async Task<TeamRow> RenameTeamAsync(long teamId, string? newName, CancellationToken ct = default)
    {
        var name = TeamNames.Normalize(newName);
        if (name.Length == 0 || name.Contains('/')) throw new BusRefusal("bad_name", "a team name is non-empty and has no '/'");
        // Linked, the org is asked first (the branch part stays the team's as it is: a rename keeps the team's branches); unlinked or offline the rename
        // goes on and the team's key and part are confirmed later.
        var reserved = false;
        var before = await WithGate(() => _store.TeamKey(teamId), ct);
        if (before is { Key.Length: > 0, Uid.Length: > 0 } && !string.Equals(before.Name, name, StringComparison.Ordinal))
            reserved = await ReserveKeyAsync(Guid.Parse(before.Uid), before.Key, ct, "rename", before.Name, before.Aliases);
        var (row, old) = await WithGate(() =>
        {
            var current = _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            if (string.Equals(current.Name, name, StringComparison.Ordinal)) return (current, (string?)null);
            if (_store.Teams().Any(t => t.Id != teamId && TeamNames.Same(t.Name, name)))
                throw new BusRefusal("exists", $"there is already a team named '{name}'. Choose another name.");
            RefuseBranchPartTaken(name, current.Name);
            var running = RunningInTeam(teamId);
            if (running.Count > 0)
                throw new BusRefusal("busy", $"'{current.Name}' cannot be renamed while {string.Join("; ", running)}. " +
                    "Wait for that to finish, or stop it, then try again. Nothing was changed.");
            var was = _store.InTransaction(() => _store.RenameTeam(teamId, name));
            Teams.TeamRepos.KeepBranchPart(was, null);
            Teams.TeamRepos.KeepBranchPart(name, _store.TeamBranchName(teamId));
            if (!reserved) _store.SetTeamKeyConfirmed(teamId, false);
            return (_store.Team(teamId)!, was);
        }, ct);
        if (old is not null)
        {
            Log($"team {old}: renamed to {row.Name} (its key, folder and branches stay)");
            if (before is not null) await RecheckKeyClashesAsync(before, ct);
        }
        return row;
    }

    /// <summary>
    /// Writes every stored team name in its normal form (<see cref="TeamNames.Normalize"/>), by the rename, so the
    /// addresses and rows that carry the name follow. Repeatable: a name already normal is left alone. The folder, key
    /// and branch part stay (the rename keeps them). A name whose normal form another team already has is left as it is
    /// and reported, never merged. Returns one line per team changed or left. Call under the gate.
    /// </summary>
    internal List<string> NormalizeTeamNames()
    {
        var report = new List<string>();
        foreach (var team in _store.Teams().OrderBy(t => t.Id).ToList())
        {
            var name = TeamNames.Normalize(team.Name);
            if (name.Length == 0 || string.Equals(name, team.Name, StringComparison.Ordinal)) continue;
            if (_store.Teams().Any(t => t.Id != team.Id && TeamNames.Same(t.Name, name)))
            {
                report.Add($"team '{team.Name}' (id {team.Id}) keeps its name: another team is already named '{name}'");
                continue;
            }
            var was = _store.InTransaction(() => _store.RenameTeam(team.Id, name));
            Teams.TeamRepos.KeepBranchPart(was, null);
            Teams.TeamRepos.KeepBranchPart(name, _store.TeamBranchName(team.Id));
            report.Add($"team '{was}' renamed '{name}'");
        }
        foreach (var line in report) Log(line);
        return report;
    }

    /// <summary>Refuses a name whose branch part another team (in any state) has, naming that team and a free name.
    /// <paramref name="except"/>: the team being renamed. Call under the gate.</summary>
    private void RefuseBranchPartTaken(string name, string? except)
    {
        var names = _store.Teams().Select(t => t.Name).ToList();
        if (Teams.TeamRepos.BranchPartHolder(name, names, except) is { } holder)
            throw new BusRefusal("exists", Teams.TeamRepos.BranchPartTakenMessage(name, holder, names, except));
    }

    /// <summary>The live check of a team name's branch part (teams.checkBranchName): whether it is free, else which team has
    /// it and a free name. <paramref name="teamId"/>: the team being renamed, or 0 for a new one.</summary>
    public Task<(bool Free, string? Holder, string? Suggestion, string? Message)> CheckBranchPartAsync(string? name, long teamId, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var n = TeamNames.Normalize(name);
            if (n.Length == 0) return (true, (string?)null, (string?)null, (string?)null);
            var names = _store.Teams().Select(t => t.Name).ToList();
            var except = teamId > 0 ? _store.Team(teamId)?.Name : null;
            if (Teams.TeamRepos.BranchPartHolder(n, names, except) is not { } holder) return (true, null, null, null);
            return (false, holder, Teams.TeamRepos.FreeNameFor(n, names, except), Teams.TeamRepos.BranchPartTakenMessage(n, holder, names, except));
        }, ct);

    /// <summary>The team's folder name under teams/ (0100 teams.folder); null when there is no such team.</summary>
    public Task<string?> TeamFolderAsync(long teamId, CancellationToken ct = default) => WithGate(() => _store.TeamFolder(teamId), ct);

    /// <summary>What of the team is running now, in words (empty: nothing). Under the gate.</summary>
    private List<string> RunningInTeam(long teamId)
    {
        var running = new List<string>();
        foreach (var m in _store.TeamMembers(teamId))
        {
            if (_active.Values.Any(a => a.Context.Member.Id == m.Id)) running.Add($"{m.Name} is running");
            else if (HasSession(m.Id)) running.Add($"{m.Name} has a terminal session");
            else if (_membersResetting.Contains(m.Id)) running.Add($"{m.Name} is being reset");
        }
        var tasks = Integrations?.HostTasks?.Service.Store.RunningRuns().Count(r => r.TeamId == teamId) ?? 0;
        if (tasks > 0) running.Add(tasks == 1 ? "one of its host tasks is running" : $"{tasks} of its host tasks are running");
        return running;
    }
}
