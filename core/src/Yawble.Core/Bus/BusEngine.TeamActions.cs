using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>Whether a team is quiet enough to archive or delete, and if not, what is still working (in words).</summary>
public sealed record TeamQuiet(bool Quiet, IReadOnlyList<string> Working, IReadOnlyList<long> OpenDeliverables);

/// <summary>
/// The person's team actions: pause and resume, archive and unarchive,
/// delete, and the team's environment variables. A paused team's work waits in place; an archived one is put away whole
/// and does no work; a deleted one is gone (the message log keeps its history).
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>Pauses a team: it takes no new runs (a run already going finishes); queued work waits; triggers skip.</summary>
    public Task PauseTeamAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            _store.InTransaction(() =>
            {
                if (_store.Teams().Single(t => t.Id == id).Paused) return;
                _store.SetPaused(id, true);
                _store.DequeueTeamRuns(id);
            });
            Log($"team {team}: paused");
            return true;
        }, ct);

    /// <summary>Resumes a paused team: its waiting work queues again, oldest first. Refused while archived.</summary>
    public Task ResumeTeamAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var row = TeamRow(team);
            if (_store.KillHeld()) throw new BusRefusal(KillHeldCode, KillHeldText);
            if (row.Archived) throw new BusRefusal("archived", $"'{team}' is archived; unarchive it first (it comes back paused), then resume it");
            if (_store.DrainOf(row.Id) is { State: Draining })
                throw new BusRefusal("draining", $"'{team}' is still pausing; cancel that first, then resume it");
            _store.InTransaction(() =>
            {
                _store.SetPaused(row.Id, false);
                _store.SetDrain(row.Id, null); // a drained team the person resumes is an ordinary team again
            });
            Log($"team {team}: resumed");
            Signal();
            return true;
        }, ct);

    public Task<TeamQuiet> TeamQuietAsync(string team, CancellationToken ct = default) =>
        WithGate(() => Quiet(TeamId(team)), ct);

    /// <summary>
    /// Archives a quiet team: kept whole (members, settings, repository, history), it does no work and takes no
    /// instructions, and it is paused. Refused while any member runs, has a session, or has work waiting.
    /// </summary>
    public Task ArchiveTeamAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            if (_store.DrainOf(id) is { State: Draining })
                throw new BusRefusal("draining", $"'{team}' is still pausing; cancel that first. Nothing was changed.");
            var quiet = Quiet(id);
            if (!quiet.Quiet) throw new BusRefusal("not_quiet", NotQuiet(team, quiet));
            _store.InTransaction(() =>
            {
                _store.SetArchived(id, true);
                _store.SetDrain(id, null);
                _store.DequeueTeamRuns(id);
            });
            Log($"team {team}: archived");
            return true;
        }, ct);

    /// <summary>
    /// Archives a team whose move ended: the new computer has it. Refused as <see cref="ArchiveTeamAsync"/> refuses, except that instructions still
    /// waiting do not refuse it. They went with the team, so they are taken off this one in the same step: taken out of the archive it does them
    /// again otherwise. Their messages stay in the history.
    /// </summary>
    /// <param name="packedSeq">The last message the package holds, or null when that is not known.</param>
    /// <returns>How many waiting instructions were removed, and how many of them were told after the package was made.</returns>
    internal Task<(int Removed, int After)> ArchiveMovedTeamAsync(string team, long? packedSeq, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            if (_store.DrainOf(id) is { State: Draining })
                throw new BusRefusal("draining", $"'{team}' is still pausing; cancel that first. Nothing was changed.");
            var quiet = Quiet(id, waitingToo: false);
            if (!quiet.Quiet) throw new BusRefusal("not_quiet", NotQuiet(team, quiet));
            var removed = _store.InTransaction(() =>
            {
                var members = _store.TeamMembers(id);
                var names = members.Select(m => m.Qualified).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var waiting = _store.Pending(started: false).Where(p => names.Contains(p.Subscriber)).ToList();
                foreach (var m in members) _store.DropWaiting(m.Id, m.Qualified);
                _store.SetArchived(id, true);
                _store.SetDrain(id, null);
                _store.DequeueTeamRuns(id);
                return (waiting.Count, waiting.Count(p => p.Seq > packedSeq));
            });
            Log($"team {team}: archived");
            return removed;
        }, ct);

    /// <summary>Whether the team is paused and nobody in it is working; instructions may wait.</summary>
    internal Task<bool> TeamPausedAndIdleAsync(string team, CancellationToken ct = default) =>
        WithGate(() => TeamRow(team).Paused && Quiet(TeamId(team), waitingToo: false).Quiet, ct);

    /// <summary>Unarchives a team. It comes back paused: nothing starts until the person resumes it.</summary>
    public Task UnarchiveTeamAsync(string team, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            _store.InTransaction(() =>
            {
                _store.SetArchived(id, false);
                _store.SetPaused(id, true);
            });
            Log($"team {team}: unarchived (paused)");
            return true;
        }, ct);

    /// <summary>
    /// Deletes a quiet team: its members, their subscriptions, queue and settings, its triggers and skills, its Board
    /// cards, and its folder in the app's data (the members' clones and workspaces, and the repository when the app made
    /// it). A repository folder the person picked is never touched. The message log keeps the history.
    /// </summary>
    /// <remarks>
    /// The team leaves the database inside the gate, in one transaction; its folder is removed after the gate is
    /// released, so a large folder holds up nobody else. The order is the database first: a core that stops in between
    /// leaves a folder without a team, never a team without its folder. Until the folder is gone a new team may not
    /// take the name (its folder would be the one being removed).
    /// </remarks>
    /// <returns>What could not be removed from disk (in use, say), in words; empty when everything went.</returns>
    public async Task<IReadOnlyList<string>> DeleteTeamAsync(string team, CancellationToken ct = default) =>
        (await DeleteFoundTeamAsync(() => TeamRow(team), ct))!;

    /// <summary>
    /// Deletes a team as <see cref="DeleteTeamAsync"/> does, and lets the caller read what goes with it first:
    /// <paramref name="before"/> gets the team's id in the same hold of the gate as the delete. It only reads; a team that
    /// is not quiet is still refused after it.
    /// </summary>
    internal async Task<IReadOnlyList<string>> DeleteTeamAfterReadingAsync(string team, Action<long> before, CancellationToken ct = default) =>
        (await DeleteFoundTeamAsync(() =>
        {
            var row = TeamRow(team);
            before(row.Id);
            return row;
        }, ct))!;

    /// <summary>
    /// Deletes a team as <see cref="DeleteTeamAsync"/> does, but only when it is still the very team the caller looked at: the check and the delete are one
    /// hold of the gate, so nothing can happen to the team in between. The check comes before the quiet check, which
    /// here lets instructions wait: they came with the team, which is still on the computer it was to leave.
    /// </summary>
    /// <param name="samePause">Also only when it is not archived and still in the pause of <paramref name="pausedAt"/>; without a value there it is never deleted.</param>
    /// <param name="pausedAt">The pause exactly as <see cref="TeamPauseAsync"/> gave it.</param>
    /// <returns>Whether it was deleted; false: it is another team, or there is none, and nothing at all was changed.</returns>
    internal async Task<bool> DeleteTeamIfSameAsync(long teamId, Guid uid, bool samePause, string? pausedAt, CancellationToken ct = default) =>
        await DeleteFoundTeamAsync(() =>
        {
            if (_store.Team(teamId) is not { } row || !Guid.TryParse(_store.TeamKey(teamId)?.Uid, out var has) || has != uid) return null;
            if (samePause && (pausedAt is null || row.Archived || !string.Equals(row.PausedAt, pausedAt, StringComparison.Ordinal))) return null;
            return row;
        }, ct, waitingToo: false) is not null;

    /// <summary>The delete itself.</summary>
    /// <param name="find">Under the gate, in the same hold as the delete: the team to delete, or null to change nothing.</param>
    /// <returns>What could not be removed from disk; null when <paramref name="find"/> gave no team.</returns>
    private async Task<IReadOnlyList<string>?> DeleteFoundTeamAsync(Func<TeamRow?> find, CancellationToken ct, bool waitingToo = true)
    {
        var found = await WithGate<(string Name, string? Folder)?>(() =>
        {
            if (find() is not { } row) return null;
            var quiet = Quiet(row.Id, waitingToo);
            if (!quiet.Quiet) throw new BusRefusal("not_quiet", NotQuiet(row.Name, quiet));
            foreach (var m in _store.TeamMembers(row.Id)) _statusLines.TryRemove(m.Id, out _);
            var root = Repos?.TeamRoot(row.Name);
            Integrations?.ForgetTeam(row.Id, row.Name);
            var keyUid = _store.TeamKey(row.Id)?.Uid;
            _store.InTransaction(() =>
            {
                // The org frees the team's key and branch part once it answers; until then the uid is kept, so nothing is dropped silently.
                if (!string.IsNullOrEmpty(keyUid)) _store.SetPendingKeyDelete(keyUid, true);
                _store.DeleteTeam(row.Id);
            });
            Teams.TeamRepos.KeepBranchPart(row.Name, null);
            Board?.ForgetTeam(row.Id);
            if (root is not null) _teamFoldersGoing.Add(row.Name);
            return (row.Name, root);
        }, ct, nameof(DeleteTeamAsync));
        if (found is not var (name, folder)) return null;
        // Linked: the org frees the key, old keys and branch part now. Offline or unlinked: asked again on the next link.
        try { await FlushTeamKeyDeletesAsync(CancellationToken.None); }
        catch (Exception e) { Log($"team {name}: the org was not told of the delete yet: {e.Message}"); }
        var left = new List<string>();
        if (folder is not null)
        {
            // The team is gone from the database: its folder goes whatever becomes of the caller's token.
            try
            {
                await Task.Run(() =>
                {
                    if (!Directory.Exists(folder)) return;
                    try { RemoveFolder(folder); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add($"{folder}: {e.Message}"); }
                }, CancellationToken.None);
            }
            finally
            {
                await WithGate(() => { _teamFoldersGoing.Remove(name); }, CancellationToken.None);
            }
        }
        Log($"team {name}: deleted");
        return left;
    }

    /// <summary>The deleted teams whose folders are being removed now, by name. Under the gate.</summary>
    private readonly HashSet<string> _teamFoldersGoing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Removes a folder and everything in it: a deleted team's folder, a reset member's working copy (tests set a fake that waits).</summary>
    internal Action<string> RemoveFolder { get; set; } = DeleteTree;

    /// <summary>Under the gate: refuses a new team the name of one whose folder is still being removed.</summary>
    private void RefuseWhileFolderGoes(string name)
    {
        if (_teamFoldersGoing.Contains(name))
            throw new BusRefusal("busy", $"the deleted team '{name}' is still being removed from this computer. Try again in a moment.");
    }

    /// <summary>
    /// Removes a folder whose git objects are read-only (Windows refuses to delete those as they are), never following a
    /// link in it (<see cref="Ops.TreeRemoval"/>); an IOException names what is left.
    /// </summary>
    private static void DeleteTree(string folder) => Ops.TreeRemoval.Delete(folder);

    /// <summary>
    /// The team's environment variables: every name with its value. A value this computer cannot read (its key is not
    /// in this computer's credential store) comes as <see cref="TeamEnv.UnreadableValue"/>.
    /// </summary>
    /// <summary>What the team needs re-entered elsewhere, by name only (<see cref="BusStore.TeamSecretsManifest"/>): no value is read.</summary>
    public Task<SecretsManifest> TeamSecretsManifestAsync(string team, CancellationToken ct = default) =>
        WithGate(() => _store.TeamSecretsManifest(TeamId(team)), ct);

    public Task<IReadOnlyDictionary<string, string>> TeamEnvAsync(string team, CancellationToken ct = default) =>
        WithGate(() => TeamEnvVault.Read(_options.EnvVault, _store.TeamEnvJson(TeamId(team))).Shown, ct);

    /// <summary>Replaces the team's environment variables (whole). Refused, with every problem named, when any is invalid.</summary>
    /// <param name="hiddenValues">The caller saw the values hidden (a Cloud Link viewer): an entry that still holds
    /// <see cref="TeamEnv.HiddenValue"/> keeps its stored value (<see cref="TeamEnv.KeepHidden"/>).</param>
    /// <remarks>The values are stored sealed (<see cref="TeamEnvVault"/>). An entry that holds
    /// <see cref="TeamEnv.UnreadableValue"/> leaves the stored, unreadable value of that name as it is.</remarks>
    public Task<IReadOnlyDictionary<string, string>> SetTeamEnvAsync(string team, IReadOnlyList<KeyValuePair<string, string>> entries, CancellationToken ct = default,
        bool hiddenValues = false) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            var stored = _store.TeamEnvJson(id);
            if (hiddenValues)
            {
                var (kept, missing) = TeamEnv.KeepHidden(entries, TeamEnvVault.Read(_options.EnvVault, stored).Shown);
                if (missing.Count != 0) throw new BusRefusal("bad_env", "nothing was saved: " + string.Join("; ", missing));
                entries = kept;
            }
            var problems = TeamEnv.Problems(entries);
            if (problems.Count != 0) throw new BusRefusal("bad_env", "nothing was saved: " + string.Join("; ", problems));
            var (json, unsealed) = TeamEnvVault.Write(_options.EnvVault, entries, stored);
            if (json is null) throw new BusRefusal("bad_env", "nothing was saved: " + string.Join("; ", unsealed));
            _store.SetTeamEnv(id, json);
            return TeamEnvVault.Read(_options.EnvVault, _store.TeamEnvJson(id)).Shown;
        }, ct);

    /// <summary>
    /// Reads, or sets when <paramref name="on"/> is given, the team's "Allow localhost (macOS)" (0054; off by default):
    /// whether its macOS runs may open local ports and reach any service on the Mac's loopback. The value now.
    /// </summary>
    public Task<bool> TeamLocalhostAsync(string team, bool? on, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            if (on is { } v && v != _store.TeamAllowsLocalhost(id))
            {
                _store.SetTeamAllowsLocalhost(id, v);
                Log($"team {team}: Allow localhost (macOS) turned {(v ? "on" : "off")}");
            }
            return _store.TeamAllowsLocalhost(id);
        }, ct);

    /// <summary>Reads, or sets when <paramref name="on"/> is given, whether the Manager may hire new members for this team.</summary>
    public Task<bool> TeamAllowHiringAsync(string team, bool? on, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            if (on is { } value && value != _store.TeamAllowsHiring(id))
            {
                _store.SetTeamAllowsHiring(id, value);
                Log($"team {team}: Allow new hiring turned {(value ? "on" : "off")}");
            }
            return _store.TeamAllowsHiring(id);
        }, ct);

    // ------------------------------------------------------------------ standing approvals (0024)

    public Task<IReadOnlyList<TeamApproval>> TeamApprovalsAsync(string team, CancellationToken ct = default) =>
        WithGate(() => _store.Approvals(TeamId(team)), ct);

    /// <summary>Something the person approves for the team once and for all; the Manager is told it in every run.</summary>
    public Task<TeamApproval> AddTeamApprovalAsync(string team, string text, string? by, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var id = TeamId(team);
            var t = (text ?? "").Trim();
            if (t.Length == 0) throw new BusRefusal("bad_params", "say what is approved");
            if (t.Length > 500) throw new BusRefusal("bad_params", "keep a standing approval under 500 characters");
            var added = _store.AddApproval(id, t, by);
            Log($"team {team}: standing approval {added}: {t}");
            return _store.Approvals(id).Single(a => a.Id == added);
        }, ct);

    public Task RemoveTeamApprovalAsync(string team, long id, CancellationToken ct = default) =>
        WithGate(() =>
        {
            _store.RemoveApproval(TeamId(team), id);
            return true;
        }, ct);

    // ------------------------------------------------------------------ helpers

    private TeamRow TeamRow(string team)
    {
        var teams = _store.Teams();
        return TeamNames.Find(teams, t => t.Name, team)
            ?? throw new BusRefusal("no_such_team", TeamNames.NotFound(team, teams.Select(t => t.Name)));
    }

    /// <summary>
    /// Who in the team is working (running, in a session, being reset) and, unless <paramref name="waitingToo"/> is false, who has instructions
    /// not yet started: each member named (the archive's check).
    /// </summary>
    private TeamQuiet Quiet(long teamId, bool waitingToo = true)
    {
        Pump(); // an instruction just told, not yet handed to its member, is work waiting too
        var working = new List<string>();
        var unstarted = _store.Pending(started: false);
        foreach (var m in _store.TeamMembers(teamId))
        {
            var what = new List<string>();
            if (_active.Values.Any(a => a.Context.Member.Id == m.Id)) what.Add("is running");
            if (HasSession(m.Id)) what.Add("has a terminal session");
            if (_membersResetting.Contains(m.Id)) what.Add("is being reset");
            var waiting = unstarted.Count(p => string.Equals(p.Subscriber, m.Qualified, StringComparison.OrdinalIgnoreCase));
            if (waitingToo && waiting > 0) what.Add($"has {waiting} instruction{(waiting == 1 ? "" : "s")} waiting");
            if (what.Count > 0) working.Add($"{m.Name} {string.Join(" and ", what)}");
        }
        var team = _store.Teams().Single(t => t.Id == teamId).Name;
        var open = _store.DeliverablesOf(team, -1).Select(w => w.Id).Where(w => !_store.DeliverableEnded(w)).ToArray();
        return new TeamQuiet(working.Count == 0, working, open);
    }

    private static string NotQuiet(string team, TeamQuiet q) =>
        $"'{team}' is not quiet: {string.Join("; ", q.Working)}. Wait for that work to finish, or stop it, then try again. Nothing was changed.";

    /// <summary>A paused or archived team's member: its work waits and it takes no new runs.</summary>
    private bool Held(MemberRef member, IReadOnlySet<long> held) => held.Contains(member.TeamId);
}
