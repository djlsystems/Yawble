using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Yawble.Core.Teams;

/// <summary>What a confirmed restart did: the plain sentence, the backup, whether origin's copy moved, and whether the app has more to do (<c>Finished</c> false).</summary>
public sealed record RestartResult(string Message, string BackupId, bool OriginUpdated, bool Finished);

/// <summary>
/// The restart itself, its journal and its recovery. Every step runs under the team's lock and is safe to run again: the
/// manifest's phase says how far it got, and each step looks at what is really there before it acts.
/// </summary>
public sealed partial class TeamRepos
{
    private readonly ConcurrentDictionary<string, string> _restartProblems = new();
    private readonly ConcurrentDictionary<long, byte> _restartRecoveries = new();

    /// <summary>The last recovery the app started in the background (the start-up one, or a retry); tests wait on it.</summary>
    internal Task RestartRecovery { get; private set; } = Task.CompletedTask;

    private sealed record RestartAdvance(bool Finished, bool RolledBack, string? Problem, string Code, bool OriginUpdated);

    private static bool HasFiles(string dir)
    {
        try { return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    // ------------------------------------------------------------------ what an unfinished restart blocks

    private IEnumerable<RestartManifest> OpenRestarts(long teamId) =>
        RestartJournals().Select(j => j.Manifest).OfType<RestartManifest>().Where(m => m.TeamId == teamId && m.Phase != RestartPhases.Done);

    private string OpenRestartWords(RestartManifest open)
    {
        var why = _restartProblems.TryGetValue(open.Id, out var p) ? $" ({p})" : "";
        return $"the restart of {open.Member}'s {open.Branch} (backup {open.Id}) is not finished yet (it stopped at {open.Phase}){why}; the app finishes it by itself";
    }

    /// <summary>
    /// A plain reason when <paramref name="member"/> has a restart that is not finished (it may not start a run or a session
    /// until the app has finished it), else null. With <paramref name="retry"/> the app also tries to finish it in the background.
    /// </summary>
    public string? UnfinishedRestartReason(long teamId, string member, bool retry = false)
    {
        var open = OpenRestarts(teamId).FirstOrDefault(m => string.Equals(m.Member, member, StringComparison.OrdinalIgnoreCase));
        if (open is null) return null;
        if (retry) RetryRestartsInBackground(teamId);
        return $"{member} cannot start yet: {OpenRestartWords(open)}.";
    }

    /// <summary>A plain reason when the member branch <paramref name="branch"/> has a restart that is not finished (nothing may move, push or delete it), else null.</summary>
    public string? UnfinishedRestartOfBranch(long teamId, string branch) =>
        OpenRestarts(teamId).FirstOrDefault(m => string.Equals(m.Branch, branch, StringComparison.OrdinalIgnoreCase)) is { } open
            ? $"{OpenRestartWords(open)}, so {branch} is left alone"
            : null;

    // ------------------------------------------------------------------ the action

    private async Task<RestartResult> RunRestartLockedAsync(long teamId, string team, string shown, TeamRepo repo, RepoUser user, RestartPlan plan,
        Func<CancellationToken, Task<string?>>? running, CancellationToken ct)
    {
        var path = repo.Path;
        var id = _clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        var folder = Path.Combine(BranchRestartsRoot, id);
        var m = new RestartManifest
        {
            Id = id, TeamId = teamId, Team = team, Member = user.Member, Repo = shown, Branch = user.Branch, BaseBranch = repo.BaseBranch,
            BaseSha = plan.NewSha, CloneSha = plan.CloneSha, TeamSha = plan.TeamSha, OriginSha = plan.OriginSha, OriginChanged = plan.OriginChanges,
            At = Now(), Phase = RestartPhases.Prepared,
        };
        try
        {
            Directory.CreateDirectory(folder);
            await WriteRestartBundleAsync(path, folder, m, ct);
            SaveManifest(folder, m);
            // The manifest is on disk first, then "running" is asked again: a session that asks for the terminal from here on
            // finds the manifest, and one asked for before is seen by this check (queued or open).
            if (running is not null && await running(ct) is { } why)
                throw new TeamGitRefusal("running", $"{user.Member} is running ({why}), so its clone may still move: start the branch again after the run ends or the terminal is closed. Nothing changed.");
        }
        catch
        {
            RemoveJournal(folder);
            throw;
        }

        var outcome = await AdvanceRestartLockedAsync(m, folder, repo, user, recovering: false, ct);
        if (outcome.RolledBack) throw new TeamGitRefusal(outcome.Code, outcome.Problem ?? "the restart was not done. Nothing changed.");
        if (!outcome.Finished)
        {
            _restartProblems[id] = outcome.Problem ?? "waiting";
            return new RestartResult($"{user.Member}'s branch {user.Branch} in {shown} is started again as far as it could go: {outcome.Problem}. "
                + $"The app finishes it by itself; {user.Member} cannot start until then. The old clone is kept in backup {id}.", id, outcome.OriginUpdated, false);
        }
        _restartProblems.TryRemove(id, out _);
        var originText = outcome.OriginUpdated ? $" Origin's copy of {user.Branch} is at {Short(plan.NewSha)} now." : $" {plan.OriginNote}";
        return new RestartResult($"{user.Member}'s branch {user.Branch} in {shown} now starts again from {repo.BaseBranch} ({Short(plan.NewSha)}), in a new clone."
            + $" The old clone folder and the old commits are kept in backup {id} ({folder}).{originText}", id, outcome.OriginUpdated, true);
    }

    private async Task WriteRestartBundleAsync(string path, string folder, RestartManifest m, CancellationToken ct)
    {
        var refs = new List<string>();
        try
        {
            var n = 0;
            foreach (var sha in new[] { m.TeamSha, m.OriginSha }.OfType<string>().Distinct())
            {
                var name = $"refs/sandbox/restart/{m.Id}/{n++}";
                await Git.RunAsync(path, ct, "update-ref", name, sha);
                refs.Add(name);
            }
            if (refs.Count > 0)
            {
                var made = await Git.TryRunAsync(path, ["bundle", "create", "-q", Path.Combine(folder, RestartBundleFile), .. refs], ct);
                if (made.ExitCode != 0) throw new GitException("could not write the backup of the old commits: " + made.Stderr.Trim());
            }
        }
        finally
        {
            foreach (var r in refs) await Git.TryRunAsync(path, ["update-ref", "-d", r], CancellationToken.None);
        }
    }

    private static void SaveManifest(string folder, RestartManifest m)
    {
        var file = Path.Combine(folder, RestartManifestFile);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(m, RestartJson));
        File.Move(temp, file, overwrite: true);
    }

    private static RestartManifest? ReadManifest(string folder)
    {
        try
        {
            var file = Path.Combine(folder, RestartManifestFile);
            return File.Exists(file) ? JsonSerializer.Deserialize<RestartManifest>(File.ReadAllText(file), RestartJson) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Reach(string folder, RestartManifest m, string phase)
    {
        m.Phase = phase;
        SaveManifest(folder, m);
        RestartPhaseReached?.Invoke(phase);
    }

    /// <summary>Tests only: called after each phase is on disk; throwing from it stands for the app stopping there.</summary>
    internal Action<string>? RestartPhaseReached { get; set; }

    /// <summary>Tests only: stands in for the commands that reach origin (ls-remote, push), since git's local transport cannot run in a sandbox.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<GitResult>>? RestartOriginSeam { get; set; }

    /// <summary>Tests only: stands in for the clone into the temporary folder (it is given that folder's path and makes it).</summary>
    internal Func<string, CancellationToken, Task>? RestartCloneSeam { get; set; }

    private Task<GitResult> RestartOriginAsync(string path, IReadOnlyList<string> args, CancellationToken ct) =>
        RestartOriginSeam is { } seam ? seam(args, ct) : Pusher.RunAsync(path, args, ct);

    private static void RemoveJournal(string folder)
    {
        try
        {
            var manifest = Path.Combine(folder, RestartManifestFile);
            if (File.Exists(manifest)) File.Delete(manifest);
            Ops.TreeRemoval.Remove(folder, []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a leftover folder is listed as unreadable */ }
    }

    // ------------------------------------------------------------------ the phases

    /// <summary>
    /// Goes on from the manifest's phase. <paramref name="recovering"/>: the app found it unfinished (a stop, or a failure it could
    /// not finish): what was not yet changed is rolled back instead of started.
    /// </summary>
    private async Task<RestartAdvance> AdvanceRestartLockedAsync(RestartManifest m, string folder, TeamRepo repo, RepoUser user, bool recovering, CancellationToken ct)
    {
        var path = repo.Path;
        var branch = m.Branch;
        var clone = user.ClonePath;
        var held = Path.Combine(folder, RestartCloneFolder);
        var newSha = m.BaseSha ?? throw new InvalidOperationException("the restart has no base commit recorded");
        var originUpdated = false;
        RestartAdvance Open(string why) => new(false, false, why, "unfinished", originUpdated);

        if (m.Phase == RestartPhases.Prepared)
        {
            if (recovering) return await RollBackRestartAsync(m, folder, clone, held, null, null);
            Reach(folder, m, RestartPhases.Moving);
        }

        if (m.Phase == RestartPhases.Moving)
        {
            var here = HasFiles(clone);
            var there = HasFiles(held);
            if (here && there) return Open("both the clone folder and the backup hold files, so the app cannot tell which is the old clone");
            if (here && recovering) return await RollBackRestartAsync(m, folder, clone, held, null, null);
            if (here)
            {
                try
                {
                    if (Directory.Exists(held)) Directory.Delete(held);
                    Directory.Move(clone, held);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return await RollBackRestartAsync(m, folder, clone, held, "folder",
                        $"{user.Member}'s clone folder cannot be moved ({PushRefusal.OneLine(e.Message, 200)}): a program may have a file in it open. Nothing changed.");
                }
            }
            Reach(folder, m, m.OriginChanged ? RestartPhases.Pushing : RestartPhases.Pushed);
        }

        if (m.Phase == RestartPhases.Pushing)
        {
            var tip = await OriginTipAsync(path, branch, ct);
            if (!tip.Reachable)
            {
                return recovering ? Open($"origin cannot be reached ({tip.Error})")
                    : await RollBackRestartAsync(m, folder, clone, held, "push_failed", $"origin cannot be reached ({tip.Error}); nothing changed.");
            }
            if (tip.Sha == newSha) originUpdated = true;
            else if (tip.Sha is not null && tip.Sha == m.OriginSha)
            {
                var run = await RestartOriginAsync(path, ["push", "--porcelain", "--no-verify", $"--force-with-lease=refs/heads/{branch}:{m.OriginSha}",
                    "origin", $"{newSha}:refs/heads/{branch}"], ct);
                if (run.ExitCode == 0) originUpdated = true;
                else
                {
                    var said = PersonGitPush.Redact(string.Join('\n', run.Stderr, run.Stdout).Trim());
                    if (PersonGitPush.IsRefused(said))
                        return await RollBackRestartAsync(m, folder, clone, held, "push_rejected", $"origin refused to move {branch}: {PushRefusal.WhyOf(said)}. Nothing changed.");
                    var again = await OriginTipAsync(path, branch, ct);
                    if (again.Reachable && again.Sha == newSha) originUpdated = true;
                    else if (again.Reachable)
                        return await RollBackRestartAsync(m, folder, clone, held, "push_failed", $"origin's {branch} was not changed ({PushRefusal.OneLine(said, 300)}). Nothing changed.");
                    else return Open($"the push to origin may or may not have gone through ({PushRefusal.OneLine(said, 300)}); the app asks origin again");
                }
            }
            else
            {
                return await RollBackRestartAsync(m, folder, clone, held, "push_rejected",
                    $"origin's {branch} is not at the commit last fetched any more (now {(tip.Sha is null ? "none" : Short(tip.Sha))}); nothing changed. Fetch origin and look at the plan again.");
            }
            await Git.TryRunAsync(path, ["update-ref", "refs/remotes/origin/" + branch, newSha], ct);
            Reach(folder, m, RestartPhases.Pushed);
        }
        else if (m.Phase is RestartPhases.Pushed or RestartPhases.Moved or RestartPhases.Done) originUpdated = m.OriginChanged;

        if (m.Phase == RestartPhases.Pushed)
        {
            // The team's copy moves with a compare-and-swap on the commit recorded; a copy that is neither is not ours to move.
            if (m.TeamSha is not null)
            {
                var current = await RevAsync(path, "refs/heads/" + branch, ct);
                if (current != newSha)
                {
                    if (current != m.TeamSha)
                        return Open($"the team's copy of {branch} is at {(current is null ? "none" : Short(current))}, not at the commit recorded for the restart ({Short(m.TeamSha)})");
                    var moved = await Git.TryRunAsync(path, ["update-ref", "-m", $"restart {branch} from {m.BaseBranch}", "refs/heads/" + branch, newSha, m.TeamSha], ct);
                    if (moved.ExitCode != 0) return Open($"the team's copy of {branch} could not be moved: {PushRefusal.OneLine(moved.Stderr, 200)}");
                }
                // No ref, and no reflog entry, keeps the old commits in the team repository: they are in the backup.
                await Git.TryRunAsync(path, ["reflog", "expire", "--expire=now", "--expire-unreachable=now", "refs/heads/" + branch], ct);
                if (m.OriginChanged) await Git.TryRunAsync(path, ["reflog", "expire", "--expire=now", "--expire-unreachable=now", "refs/remotes/origin/" + branch], ct);
            }
            ResetCloneRow(m);
            Reach(folder, m, RestartPhases.Moved);
        }

        if (m.Phase == RestartPhases.Moved)
        {
            await TryUpdateSharedLockedAsync(m.Team, repo, ct);
            var git = new Concierge.ConciergeGit(Git, Pusher);
            await git.AppendLogAsync(path, $"{Now()} restarted {branch} {m.TeamSha ?? "none"} -> {newSha} ({m.Member}'s clone {m.CloneSha ?? "none"}; backup {m.Id})"
                + (m.OriginChanged ? $"; origin {m.OriginSha ?? "none"} -> {newSha}" : "") + "\n", ct);
            _log?.Invoke($"team {m.Team}: restarted {branch} from {m.BaseBranch} at {Short(newSha)} (backup {m.Id}; team {m.TeamSha ?? "none"}, origin {m.OriginSha ?? "none"}, clone {m.CloneSha ?? "none"})");
            var made = await MakeNewCloneAsync(m, repo, clone, ct);
            if (made is not null) return Open(made);
            ResetCloneRow(m);
            Reach(folder, m, RestartPhases.Done);
        }
        return new RestartAdvance(true, false, null, "", originUpdated);
    }

    /// <summary>
    /// The new clone: made in a temporary folder beside the clone folder and renamed into place, so a stop halfway never leaves a half
    /// clone where a start looks. Null when it is there; otherwise why it is not. An empty clone folder counts as none.
    /// </summary>
    private async Task<string?> MakeNewCloneAsync(RestartManifest m, TeamRepo repo, string clone, CancellationToken ct)
    {
        var prefix = Path.GetFileName(clone) + ".restart-";
        var parent = Path.GetDirectoryName(clone)!;
        void Sweep()
        {
            if (!Directory.Exists(parent)) return;
            foreach (var leftover in Directory.EnumerateDirectories(parent, prefix + "*"))
                Ops.TreeRemoval.Remove(leftover, []);
        }
        var temp = clone + ".restart-" + m.Id;
        try
        {
            Sweep();
            if (!HasFiles(clone))
            {
                Directory.CreateDirectory(parent);
                if (Directory.Exists(clone)) Directory.Delete(clone);
                if (RestartCloneSeam is { } seam) await seam(temp, ct);
                else await CloneMemberAsync(Git, m.Member, m.Team, repo.Path, repo.BaseBranch, temp, m.Branch, ct);
                Directory.Move(temp, clone);
            }
            return null;
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
        {
            try { Ops.TreeRemoval.Remove(temp, []); } catch (Exception) { /* swept at the next try */ }
            return $"the new clone could not be made ({PushRefusal.OneLine(PersonGitPush.Redact(e.Message), 300)})";
        }
    }

    private async Task<RestartAdvance> RollBackRestartAsync(RestartManifest m, string folder, string clone, string held, string? code, string? why)
    {
        if (HasFiles(held))
        {
            if (HasFiles(clone))
                return new RestartAdvance(false, false, "both the clone folder and the backup hold files, so the old clone folder was not put back", "unfinished", false);
            try
            {
                if (Directory.Exists(clone)) Directory.Delete(clone);
                Directory.Move(held, clone);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new RestartAdvance(false, false, $"{why} The old clone folder could not be moved back ({PushRefusal.OneLine(e.Message, 200)})", "unfinished", false);
            }
        }
        RemoveJournal(folder);
        _restartProblems.TryRemove(m.Id, out _);
        await Task.CompletedTask;
        return new RestartAdvance(false, true, why, code ?? "", false);
    }

    private async Task<(bool Reachable, string? Sha, string Error)> OriginTipAsync(string path, string branch, CancellationToken ct)
    {
        var run = await RestartOriginAsync(path, ["ls-remote", "origin", "refs/heads/" + branch], ct);
        if (run.ExitCode != 0)
            return (false, null, PushRefusal.OneLine(PersonGitPush.Redact(string.Join('\n', run.Stderr, run.Stdout).Trim()), 300));
        var line = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => l.TrimEnd().EndsWith("\trefs/heads/" + branch, StringComparison.Ordinal));
        return (true, line?.Split('\t')[0].Trim(), "");
    }

    private void ResetCloneRow(RestartManifest m)
    {
        var extra = ExtrasOf(m.TeamId).Any(e => string.Equals(e.Name, m.Repo, StringComparison.OrdinalIgnoreCase));
        if (!extra)
            Exec("UPDATE member_clones SET fetched_sha = NULL, last_error = NULL WHERE member_id IN (SELECT id FROM members WHERE team_id = $t AND name = $n COLLATE NOCASE);",
                ("$t", m.TeamId), ("$n", m.Member));
        else
            Exec("UPDATE member_extra_clones SET fetched_sha = NULL, last_error = NULL WHERE repo_name = $r COLLATE NOCASE AND member_id IN (SELECT id FROM members WHERE team_id = $t AND name = $n COLLATE NOCASE);",
                ("$t", m.TeamId), ("$n", m.Member), ("$r", m.Repo));
    }

    // ------------------------------------------------------------------ recovery

    /// <summary>
    /// Finishes (or rolls back) the restart in <paramref name="folder"/>; the team's lock is held. True when it is no longer open. What
    /// cannot be finished now (origin cannot be reached, a folder is locked) is kept as the reason and tried again at the next call.
    /// </summary>
    private async Task<bool> FinishRestartLockedAsync(string folder, CancellationToken ct)
    {
        if (ReadManifest(folder) is not { } m || m.Phase == RestartPhases.Done) return true;
        try
        {
            // Not GitRepoAsync: it takes the team's lock, which is held.
            var extra = ExtrasOf(m.TeamId).FirstOrDefault(e => string.Equals(e.Name, m.Repo, StringComparison.OrdinalIgnoreCase));
            var repo = extra is not null ? new TeamRepo(m.TeamId, extra.Path, false, extra.BaseBranch)
                : RepoOf(m.TeamId) ?? throw new InvalidOperationException($"team {m.Team} has no repository");
            var user = RepoUsers(repo.Path).FirstOrDefault(u => u.TeamId == m.TeamId && string.Equals(u.Member, m.Member, StringComparison.OrdinalIgnoreCase));
            if (user is null)
            {
                _restartProblems[m.Id] = $"{m.Member} has no clone of {m.Repo} any more";
                return false;
            }
            var outcome = await AdvanceRestartLockedAsync(m, folder, repo, user, recovering: true, ct);
            if (outcome.Finished || outcome.RolledBack)
            {
                _restartProblems.TryRemove(m.Id, out _);
                _log?.Invoke($"team {m.Team}: the restart of {m.Member}'s {m.Branch} (backup {m.Id}) was {(outcome.Finished ? "finished" : "rolled back: " + outcome.Problem)}");
                return true;
            }
            _restartProblems[m.Id] = outcome.Problem ?? "waiting";
            return false;
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _restartProblems[m.Id] = PushRefusal.OneLine(PersonGitPush.Redact(e.Message), 300);
            return false;
        }
    }

    /// <summary>The team's lock is held: finishes every unfinished restart of <paramref name="member"/>; the reason when one cannot be finished now, else null.</summary>
    private async Task<string?> FinishRestartsOfMemberLockedAsync(long teamId, string member, CancellationToken ct)
    {
        foreach (var (folder, m) in RestartJournals())
        {
            if (m is null || m.TeamId != teamId || m.Phase == RestartPhases.Done || !string.Equals(m.Member, member, StringComparison.OrdinalIgnoreCase)) continue;
            if (!await FinishRestartLockedAsync(folder, ct))
                return $"{member} cannot start yet: {OpenRestartWords(ReadManifest(folder) ?? m)}.";
        }
        return null;
    }

    /// <summary>Every unfinished restart of the team (or of every team), each under its team's lock. Never throws for git.</summary>
    public async Task RecoverRestartsAsync(long? teamId, CancellationToken ct = default)
    {
        foreach (var group in RestartJournals().Where(j => j.Manifest is { Phase: not RestartPhases.Done } m && (teamId is null || m.TeamId == teamId))
                     .GroupBy(j => j.Manifest!.TeamId).ToList())
        {
            if (!_restartRecoveries.TryAdd(group.Key, 0)) continue;
            try
            {
                foreach (var (folder, _) in group)
                    await WithTeamLock(group.Key, () => FinishRestartLockedAsync(folder, ct), ct);
            }
            finally
            {
                _restartRecoveries.TryRemove(group.Key, out _);
            }
        }
    }

    private void RetryRestartsInBackground(long? teamId)
    {
        RestartRecovery = Task.Run(async () =>
        {
            try { await RecoverRestartsAsync(teamId); }
            catch (Exception e) when (e is not OperationCanceledException) { _log?.Invoke($"restart recovery failed: {e.Message}"); }
        });
    }
}
