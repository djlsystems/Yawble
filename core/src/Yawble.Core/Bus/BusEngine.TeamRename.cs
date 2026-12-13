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
        var name = (newName ?? "").Trim();
        if (name.Length == 0 || name.Contains('/')) throw new BusRefusal("bad_name", "a team name is non-empty and has no '/'");
        var (row, old) = await WithGate(() =>
        {
            var current = _store.Team(teamId) ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            if (string.Equals(current.Name, name, StringComparison.Ordinal)) return (current, (string?)null);
            if (_store.Teams().Any(t => t.Id != teamId && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("exists", $"there is already a team named '{name}'. Choose another name.");
            var running = RunningInTeam(teamId);
            if (running.Count > 0)
                throw new BusRefusal("busy", $"'{current.Name}' cannot be renamed while {string.Join("; ", running)}. " +
                    "Wait for that to finish, or stop it, then try again. Nothing was changed.");
            var was = _store.InTransaction(() => _store.RenameTeam(teamId, name));
            Teams.TeamRepos.KeepBranchPart(was, null);
            Teams.TeamRepos.KeepBranchPart(name, _store.TeamBranchName(teamId));
            return (_store.Team(teamId)!, was);
        }, ct);
        if (old is not null) Log($"team {old}: renamed to {row.Name} (its key, folder and branches stay)");
        return row;
    }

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
