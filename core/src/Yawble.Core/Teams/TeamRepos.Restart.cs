using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yawble.Core.Teams;

/// <summary>One commit a restart would take out of the branch.</summary>
public sealed record RestartCommit(string Sha, string Subject);

/// <summary>Another branch (a member's, or the team branch when <c>Member</c> is null) whose copy in the team repository holds a commit that goes away.</summary>
public sealed record RestartAlsoIn(string? Member, string Branch);

/// <summary>The commit each copy gets back when a backup is put back.</summary>
public sealed record RestoreTo(string? CloneSha, string? TeamSha, string? OriginSha);

/// <summary>
/// What starting a member's branch again from the base branch (or putting a backup back) would change. Every fact is in it,
/// and the token is a hash of all of them, so a change of any fact is another token.
/// </summary>
public sealed record RestartPlan(string Repo, string Branch, string Member, string BaseBranch, string NewSha,
    string? CloneSha, string? CloneHeadSha, string? CloneNote, string? TeamSha, string? OriginSha,
    bool OriginChanges, string? OriginNote, IReadOnlyList<RestartCommit> LostCommits, int LostCount,
    IReadOnlyList<RestartAlsoIn> AlsoIn, string BackupPath, long SizeBytes, string Text)
{
    /// <summary>Only a restore's plan: the commit each copy gets back.</summary>
    public RestoreTo? RestoreTo { get; init; }
}

/// <summary>The first step's answer (the plan and its token), or <c>Stale</c> when the token shown no longer fits (the new plan is in it; nothing changed).</summary>
public sealed record RestartAnswer(RestartPlan Plan, string Token, bool Stale)
{
    /// <summary>Only after a confirmed restart: what it did.</summary>
    public RestartResult? Result { get; init; }
}

/// <summary>What deleting a backup would remove, and its token.</summary>
public sealed record BackupDeletePlan(string Text, long SizeBytes, string Token, bool Stale)
{
    /// <summary>Only after a confirmed delete: what it did.</summary>
    public string? Result { get; init; }
}

/// <summary>A backup folder (the journal of one restart), as the list shows it.</summary>
public sealed record BranchBackup(string Id, string Repo, string Branch, string Member, string At, string Path, long SizeBytes,
    string? CloneSha, string? TeamSha, string? OriginSha, string State, bool CanRestore, string? WhyNot)
{
    /// <summary>The team it belongs to no longer exists: any team's dialog lists it, so it can be deleted.</summary>
    public bool Orphan { get; init; }

    /// <summary>git.branchBackupDelete would give a plan, not a refusal (the one rule is <c>TeamRepos.BackupDeleteRefusal</c>).</summary>
    public bool CanDelete { get; init; }
}

/// <summary>The journal of one restart: <c>manifest.json</c> in its backup folder. <c>Phase</c> is one of <see cref="RestartPhases"/>.</summary>
public sealed class RestartManifest
{
    public string Id { get; set; } = "";
    public long TeamId { get; set; }
    public string Team { get; set; } = "";
    public string Member { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Branch { get; set; } = "";
    public string BaseBranch { get; set; } = "";
    public string? BaseSha { get; set; }
    public string? CloneSha { get; set; }
    public string? TeamSha { get; set; }
    public string? OriginSha { get; set; }
    public bool OriginChanged { get; set; }
    public string At { get; set; } = "";
    public string Phase { get; set; } = RestartPhases.Prepared;

    /// <summary><see cref="RestartKinds.Restart"/> (a branch started again) or <see cref="RestartKinds.Restore"/> (an old branch put back; the copies recorded are the ones it replaced).</summary>
    public string Kind { get; set; } = RestartKinds.Restart;

    /// <summary>A restore only: the backup it puts back, and the commits the team's copy and origin's copy are set to.</summary>
    public string? RestoresId { get; set; }
    public string? ToTeamSha { get; set; }
    public string? ToOriginSha { get; set; }

    /// <summary>A backup that was put back: when, and the restore (a backup of its own) that did it.</summary>
    public string? RestoredAt { get; set; }
    public string? RestoredBy { get; set; }

    /// <summary>When a delete of this backup failed halfway: what is left of it can no longer be put back, only deleted.</summary>
    public string? DeleteTriedAt { get; set; }

    public RestartManifest Copy() => (RestartManifest)MemberwiseClone();
}

public static class RestartKinds
{
    public const string Restart = "restart";
    public const string Restore = "restore";
}

public static class RestartPhases
{
    public const string Prepared = "prepared";
    public const string Moving = "moving";
    public const string Pushing = "pushing";
    public const string Pushed = "pushed";
    public const string Moved = "moved";
    public const string Done = "done";
}

/// <summary>
/// Start a member's branch again from the base branch, with a backup and a way back. This part makes the plan and its token
/// and decides every refusal that the plan shows; it never changes anything.
/// </summary>
public sealed partial class TeamRepos
{
    /// <summary>The folder under the app's data folder that holds one folder (backup and journal) per restart.</summary>
    public const string BranchRestartsFolder = "branch-restarts";

    public const string RestartManifestFile = "manifest.json";
    public const string RestartBundleFile = "old-commits.bundle";
    public const string RestartCloneFolder = "clone";

    /// <summary>Where the old commits of the clone are fetched into the scratch repository.</summary>
    private const string RestartCloneRefs = "refs/clones/";

    private static readonly JsonSerializerOptions RestartJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true,
    };

    /// <summary><c>&lt;app data&gt;\data\branch-restarts</c>: never granted to a member's sandbox (the data folder is always denied).</summary>
    public string BranchRestartsRoot => Path.Combine(AppDataRoot, "data", BranchRestartsFolder);

    /// <summary>The restarts' manifests, oldest first; a folder whose manifest cannot be read is listed with a null manifest.</summary>
    internal IReadOnlyList<(string Folder, RestartManifest? Manifest)> RestartJournals()
    {
        var root = BranchRestartsRoot;
        var list = new List<(string, RestartManifest?)>();
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            list.Add((dir, ReadJournal(dir)));
        }
        return list;
    }

    /// <summary>Whether an earlier restart of this member's branch in this repository is not finished (a manifest not at <see cref="RestartPhases.Done"/>).</summary>
    private RestartManifest? UnfinishedRestartOf(long teamId, string member, string repo) =>
        RestartJournals().Select(j => j.Manifest).FirstOrDefault(m => m is not null && m.TeamId == teamId && m.Phase != RestartPhases.Done
            && string.Equals(m.Member, member, StringComparison.OrdinalIgnoreCase) && string.Equals(m.Repo, repo, StringComparison.OrdinalIgnoreCase));

    private (string Repo, TeamRepo Repository) NameOfRepo(long teamId, string? repoName, TeamRepo repo)
    {
        var shown = string.IsNullOrWhiteSpace(repoName) || (repoName.Trim().Equals(MainRepoName, StringComparison.OrdinalIgnoreCase)
            && !ExtrasOf(teamId).Any(e => e.Name.Equals(MainRepoName, StringComparison.OrdinalIgnoreCase))) ? MainRepoName : repoName.Trim();
        return (shown, repo);
    }

    /// <summary>
    /// The plan to start <paramref name="member"/>'s branch again from the base branch, or, with <paramref name="confirm"/>, the
    /// plan made again and compared with the token the person was shown: another token answers <c>Stale</c> with the new plan and
    /// changes nothing. A matching token does it (<see cref="RunRestartLockedAsync"/>). Refused
    /// (<see cref="TeamGitRefusal"/>): <c>no_such_member</c>, <c>protected</c>, <c>running</c> (a run or an open terminal, as
    /// <paramref name="running"/> says), <c>unfinished</c> (an earlier restart of this branch is not finished), <c>clone</c>
    /// (the clone folder or its .git is a link), <c>no_base</c> and <c>checked_out</c>.
    /// </summary>
    public async Task<RestartAnswer> GitBranchRestartAsync(long teamId, string team, string? repoName, string member,
        Func<CancellationToken, Task<string?>>? running, string? confirm = null, CancellationToken ct = default)
    {
        var repo = await GitRepoAsync(teamId, team, string.IsNullOrWhiteSpace(repoName) ? null : repoName.Trim(), ct);
        var (shown, _) = NameOfRepo(teamId, repoName, repo);
        return await WithTeamLock(teamId, async () =>
        {
            var user = await RestartUserAsync(teamId, team, shown, repo, member, running, ct);
            var plan = await RestartPlanLockedAsync(teamId, shown, repo, user, restore: null, ct);
            var answer = await AnswerAsync(plan, "restart", confirm);
            if (confirm is null || answer.Stale) return answer;
            var result = await RunRestartLockedAsync(teamId, team, shown, repo, user, plan, running, ct);
            return answer with { Result = result };
        }, ct);
    }

    /// <summary>The backups on disk, newest first. Reads the journals only.</summary>
    public IReadOnlyList<BranchBackup> GitBranchBackups()
    {
        var list = new List<BranchBackup>();
        foreach (var (folder, m) in RestartJournals())
        {
            var id = Path.GetFileName(folder);
            long size = 0;
            try { size = Ops.FolderWalk.Size(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a folder being changed */ }
            if (m is null)
            {
                list.Add(new BranchBackup(id, "", "", "", "", folder, size, null, null, null, "unfinished", false, "its journal (manifest.json) cannot be read"));
                continue;
            }
            var done = m.Phase == RestartPhases.Done;
            var gone = RestartGoneWhy(m);
            string? whyNot = null;
            if (!done)
                whyNot = gone is not null
                    ? $"{gone}, so the {(m.Kind == RestartKinds.Restore ? "restore" : "restart")} cannot be finished; delete this backup when its old clone and commits are not needed"
                    : $"the {(m.Kind == RestartKinds.Restore ? "restore" : "restart")} is not finished (it stopped at {m.Phase}); {RetryWords(m.Member)}";
            else if (m.DeleteTriedAt is not null) whyNot = $"a delete of this backup failed halfway on {m.DeleteTriedAt}: what is left can only be deleted";
            else if (m.RestoredAt is not null)
                whyNot = $"it was put back on {m.RestoredAt}" + (m.RestoredBy is null ? "" : $"; what {m.Member} had before is in backup {m.RestoredBy}");
            else if (m.CloneSha is not null && !Directory.Exists(Path.Combine(folder, RestartCloneFolder))) whyNot = "the old clone folder is no longer in the backup";
            else if (gone is not null) whyNot = gone;
            list.Add(new BranchBackup(id, m.Repo, m.Branch, m.Member, m.At, folder, size, m.CloneSha, m.TeamSha, m.OriginSha,
                done ? "ready" : "unfinished", whyNot is null, whyNot) { Orphan = !TeamExists(m.TeamId), CanDelete = BackupDeleteRefusal(folder, m, gone) is null });
        }
        list.Reverse();
        return list;
    }

    /// <summary>
    /// "Put the old branch back": the plan (the same fields as a restart's, and <c>RestoreTo</c>) and its token; with
    /// <paramref name="confirm"/> as <see cref="GitBranchRestartAsync"/>. Also refused: <c>no_such_backup</c>, <c>unfinished</c>
    /// (the backup's restart is not finished) and <c>no_way_back</c> (the backup cannot be put back).
    /// </summary>
    public async Task<RestartAnswer> GitBranchRestoreAsync(long teamId, string team, string backupId,
        Func<CancellationToken, Task<string?>>? running, string? confirm = null, CancellationToken ct = default)
    {
        var (folder, found) = FindBackup(backupId, teamId, team);
        var repoName = found.Repo == MainRepoName ? null : found.Repo;
        var repo = await GitRepoAsync(teamId, team, repoName, ct);
        return await WithTeamLock(teamId, async () =>
        {
            // Read again under the lock: what the plan shows and the action does is what is on disk now.
            var m = ReadJournal(folder) ?? found;
            if (m.Phase != RestartPhases.Done)
                throw new TeamGitRefusal("unfinished", $"the {(m.Kind == RestartKinds.Restore ? "restore" : "restart")} of {m.Branch} (backup {m.Id}) is not finished yet (it stopped at {m.Phase}): {RetryWords(m.Member)}. Nothing changed.");
            if (m.RestoredAt is not null)
                throw new TeamGitRefusal("no_way_back", $"backup {m.Id} was already put back on {m.RestoredAt}. Nothing changed.");
            if (m.DeleteTriedAt is not null)
                throw new TeamGitRefusal("no_way_back", $"a delete of backup {m.Id} failed halfway on {m.DeleteTriedAt}, so it cannot be put back. Nothing changed.");
            var oldClone = Path.Combine(folder, RestartCloneFolder);
            if (m.CloneSha is not null && !Directory.Exists(oldClone))
                throw new TeamGitRefusal("no_way_back", $"backup {m.Id} no longer holds the old clone folder, so the branch cannot be put back. Nothing changed.");
            if (Directory.Exists(oldClone) && Ops.PathLinks.IsLink(oldClone))
                throw new TeamGitRefusal("no_way_back", $"the old clone folder in backup {m.Id} is a link, so it is not moved. Nothing changed.");
            if (m.TeamSha is null && m.CloneSha is null)
                throw new TeamGitRefusal("no_way_back", $"backup {m.Id} holds no commit of {m.Branch}. Nothing changed.");
            var user = await RestartUserAsync(teamId, team, m.Repo, repo, m.Member, running, ct);
            if (!string.Equals(user.Branch, m.Branch, StringComparison.Ordinal))
                throw new TeamGitRefusal("no_way_back", $"{user.Member} is on {user.Branch} now, not on {m.Branch} as in backup {m.Id}. Nothing changed.");
            var plan = await RestartPlanLockedAsync(teamId, m.Repo, repo, user, new RestoreTo(m.CloneSha, m.TeamSha, m.OriginSha), ct, m);
            var answer = await AnswerAsync(plan, "restore:" + m.Id, confirm);
            if (confirm is null || answer.Stale) return answer;
            var result = await RunRestartLockedAsync(teamId, team, m.Repo, repo, user, plan, running, ct, restoreOf: m);
            return answer with { Result = result };
        }, ct);
    }

    /// <summary>
    /// What deleting the backup removes (its size and the way back it takes with it), and, with a matching <paramref name="confirm"/>,
    /// the delete itself: only that one folder under <see cref="BranchRestartsFolder"/>, links inside never followed, the manifest last,
    /// so a delete that stops halfway (a locked file) leaves a listed backup that can be deleted again. Refused: <c>no_such_backup</c>,
    /// <c>link</c> (the folder is a link), <c>unfinished</c> (its restart or restore, or a restore that uses it, is not finished; not
    /// when its team, member or repository no longer exists: then the plan says it is the last copy), <c>delete_failed</c>.
    /// </summary>
    public async Task<BackupDeletePlan> GitBranchBackupDeleteAsync(long teamId, string team, string backupId, string? confirm, CancellationToken ct = default)
    {
        var (folder, found) = FindBackup(backupId, teamId, team, allowGoneTeam: true);
        return await WithTeamLock(found.TeamId, async () =>
        {
            var m = ReadJournal(folder) ?? found;
            var gone = RestartGoneWhy(m);
            if (BackupDeleteRefusal(folder, m, gone) is { } refusal) throw refusal;
            long size = 0;
            try { size = Ops.FolderWalk.Size(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a folder being changed */ }
            var copy = await TeamCopyOfDeleteAsync(m, gone, ct);
            var text = $"Delete the backup of {m.Member}'s {m.Branch} in {m.Repo} made {m.At}: {FormatSize(size)} in {folder}. "
                + "The old commits and the old clone folder are gone for good, and the branch cannot be put back afterwards."
                + (gone is null ? "" : $" {char.ToUpperInvariant(gone[0])}{gone[1..]}, so this is the last copy of the old clone"
                    + (copy?.OldCommitsStay == true ? "" : " and the old commits")
                    + (m.Phase == RestartPhases.Done ? "." : ", and the restart it belongs to was never finished."))
                + (copy is null ? "" : " " + copy.Words);
            var token = Token("delete:" + m.Id + "\n" + m.Phase + "\n" + text + "\n" + size.ToString(CultureInfo.InvariantCulture));
            var stale = confirm is not null && !string.Equals(confirm, token, StringComparison.Ordinal);
            var plan = new BackupDeletePlan(text, size, token, stale);
            if (confirm is null || stale) return plan;
            // The team's copy moves first: when that fails, the backup stays whole.
            if (copy is not null)
            {
                try { if (await ApplyTeamCopyOfDeleteAsync(m, copy, team, ct) is { } notMoved) throw new TeamGitRefusal("delete_failed", $"{notMoved}. Backup {m.Id} is kept whole; nothing was deleted."); }
                catch (GitException e) { throw new TeamGitRefusal("delete_failed", $"{PushRefusal.OneLine(PersonGitPush.Redact(e.Message), 200)}. Backup {m.Id} is kept whole; nothing was deleted."); }
            }
            var left = DeleteBackupFolder(folder, m);
            if (left.Count > 0)
                throw new TeamGitRefusal("delete_failed", $"backup {m.Id} could not be deleted completely ({string.Join("; ", left.Take(3).Select(l => PushRefusal.OneLine(l, 200)))}"
                    + $"{(left.Count > 3 ? $"; and {left.Count - 3} more" : "")}): what is left stays listed, and it can be deleted again when nothing has those files open.");
            _restartProblems.TryRemove(m.Id, out _);
            _log?.Invoke($"team {m.Team}: deleted backup {m.Id} of {m.Member}'s {m.Branch}");
            return plan with { Result = $"Backup {m.Id} is deleted: the old clone folder and the old commits are gone." + (copy is null ? "" : " " + copy.Done) };
        }, ct);
    }

    /// <summary>What deleting an unfinished restart's backup does to the team's copy of the branch: <c>Words</c> for the plan, <c>Done</c> for the result.</summary>
    private sealed record TeamCopyAction(TeamRepo Repo, string Words, string Done, string? MoveFrom, string? MoveTo, bool Expire, string? TrackingTo, bool OldCommitsStay);

    /// <summary>
    /// For an unfinished restart whose member (or clone record) is gone while its team and repository exist: where GitHub's copy is
    /// decides where the team's copy goes, so a member hired again under the same name does not start from the old commits. Null when
    /// there is nothing to say (a restore, a finished restart, a team or repository that is gone). Refused <c>push_failed</c> when
    /// origin cannot be asked while the push may have landed.
    /// </summary>
    private async Task<TeamCopyAction?> TeamCopyOfDeleteAsync(RestartManifest m, string? gone, CancellationToken ct)
    {
        if (m.Kind != RestartKinds.Restart || m.Phase == RestartPhases.Done || gone is null || m.BaseSha is not { } baseSha) return null;
        if (!TeamExists(m.TeamId) || ResolveRestartRepo(m) is not { } repo) return null;
        var branch = m.Branch;
        var current = await RevAsync(repo.Path, "refs/heads/" + branch, ct);
        string? tracking = null;
        var landed = m.Phase is RestartPhases.Pushed or RestartPhases.Moved;
        string? tipSha = null;
        if (m.Phase == RestartPhases.Pushing)
        {
            var tip = await OriginTipAsync(repo.Path, branch, ct);
            if (!tip.Reachable)
                throw new TeamGitRefusal("push_failed", $"origin cannot be asked whether the push of {branch} went through ({tip.Error}), so the team's copy cannot be settled. Nothing changed; try again.");
            tipSha = tip.Sha;
            if (tip.Sha == baseSha)
            {
                landed = true;
                tracking = baseSha;
            }
        }
        string Where(string? sha) => sha is null ? "none" : Short(sha);
        // GitHub's copy is known to hold the old commit: the restart never touched it (pushing off), or the push has not gone through.
        var originLeftAlone = landed && !m.OriginChanged && m.Phase != RestartPhases.Pushing;
        var gitHubStays = m.OriginSha is not null && m.OriginSha != baseSha
            && (originLeftAlone || (!landed && (m.Phase != RestartPhases.Pushing || tipSha == m.OriginSha)));
        if (!landed)
        {
            string stays;
            if (m.Phase != RestartPhases.Pushing)
                stays = $"GitHub's copy of {branch} was never changed, so the team's copy ({Where(current)}) and GitHub's both stay where they are, with the old commits.";
            else if (tipSha is not null && tipSha == m.OriginSha)
                stays = $"GitHub's copy of {branch} is still at the old commit, so the team's copy ({Where(current)}) and GitHub's both stay where they are, with the old commits.";
            else
                stays = $"GitHub's copy of {branch} {(tipSha is null ? "does not exist (GitHub has no such branch)" : $"is at {Short(tipSha)}, neither the base commit nor the old commit")}, so the team's copy ({Where(current)}) and GitHub's both stay where they are.";
            return new TeamCopyAction(repo, stays, "The team's copy and GitHub's copy of the branch were left as they are.", null, null, false, null, gitHubStays || (current is not null && current != baseSha));
        }
        if (current is null)
            return new TeamCopyAction(repo, $"The team has no copy of {branch}, so there is nothing to move.", "The team has no copy of the branch.", null, null, true, tracking, gitHubStays);
        if (current == baseSha)
            return new TeamCopyAction(repo, $"The team's copy of {branch} is already at the base commit {Short(baseSha)}.", $"The team's copy of the branch is at the base commit {Short(baseSha)}.", null, null, true, tracking, gitHubStays);
        if (current != m.TeamSha)
            return new TeamCopyAction(repo, $"The team's copy of {branch} is at {Short(current)}, neither the commit the restart recorded ({Where(m.TeamSha)}) nor the base ({Short(baseSha)}): it is not moved and stays where it is.",
                $"The team's copy of the branch stays at {Short(current)}.", null, null, false, null, true);
        var why = originLeftAlone
            ? $"The restart left GitHub's copy of {branch} alone, and only the team's copy on this computer moves"
            : $"GitHub's copy of {branch} is already at the base commit, so the team's copy moves";
        return new TeamCopyAction(repo, $"{why} from {Short(current)} (the old commits) to {Short(baseSha)} (the base): a member hired again starts from there.",
            $"The team's copy of the branch moved from {Short(current)} to the base commit {Short(baseSha)}.", current, baseSha, true, tracking, gitHubStays);
    }

    /// <summary>Does what <see cref="TeamCopyOfDeleteAsync"/> said; null when done, else why it could not be (nothing is deleted then).</summary>
    private async Task<string?> ApplyTeamCopyOfDeleteAsync(RestartManifest m, TeamCopyAction copy, string team, CancellationToken ct)
    {
        var path = copy.Repo.Path;
        var branch = m.Branch;
        if (copy.MoveTo is { } to)
        {
            if (await MoveTeamCopyAsync(path, branch, to, copy.MoveFrom, $"restart {branch} from {m.BaseBranch}", ct) is { } notMoved) return notMoved;
        }
        if (copy.TrackingTo is { } t) await Git.TryRunAsync(path, ["update-ref", "refs/remotes/origin/" + branch, t], ct);
        if (copy.Expire)
        {
            await ExpireBranchReflogsAsync(path, branch, false, ct);
            if (m.OriginChanged) await ExpireBranchReflogsAsync(path, branch, true, ct);
        }
        // Every case where the team's copy is at the base or absent: a restart that stopped before its own refresh left old commits in the bundle.
        if (copy.Expire) await TryUpdateSharedLockedAsync(team, copy.Repo, ct);
        return null;
    }

    /// <summary>The one rule of the delete: why backup <paramref name="m"/> may not be deleted now (a link, an unfinished restart that can still finish, a restore that uses it), else null.</summary>
    private TeamGitRefusal? BackupDeleteRefusal(string folder, RestartManifest m, string? gone)
    {
        if (Ops.PathLinks.IsLink(BranchRestartsRoot) || Ops.PathLinks.IsLink(folder))
            return new TeamGitRefusal("link", $"backup {m.Id} is a link (or junction), so nothing is deleted through it. Nothing changed.");
        if (m.Phase != RestartPhases.Done && gone is null)
            return new TeamGitRefusal("unfinished", $"the {(m.Kind == RestartKinds.Restore ? "putting back" : "restart")} of {m.Branch} (backup {m.Id}) is not finished yet (it stopped at {m.Phase}): its folder is needed to finish it. Nothing changed.");
        if (OpenRestarts(m.TeamId).FirstOrDefault(o => string.Equals(o.RestoresId, m.Id, StringComparison.Ordinal)) is { } using_)
            return new TeamGitRefusal("unfinished", $"backup {m.Id} is being put back by {using_.Id}, which is not finished yet: its folder is needed to finish it. Nothing changed.");
        return null;
    }

    /// <summary>Everything in the backup folder goes (links removed, never followed), the manifest last; what could not be removed is returned.</summary>
    private List<string> DeleteBackupFolder(string folder, RestartManifest m)
    {
        var left = new List<string>();
        // Said first, so a delete that stops halfway leaves a backup that says it can only be deleted now.
        m.DeleteTriedAt = Now();
        SaveManifest(folder, m);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToList())
        {
            if (string.Equals(Path.GetFileName(entry), RestartManifestFile, StringComparison.Ordinal)) continue;
            var link = Ops.PathLinks.IsLink(entry);
            var directory = !link && (File.GetAttributes(entry) & FileAttributes.Directory) != 0;
            left.AddRange(Ops.TreeRemoval.Attempt(entry, directory).Left);
        }
        if (left.Count > 0) return left;
        Ops.TreeRemoval.Remove(folder, left);
        if (!Directory.Exists(folder))
        {
            _journalsSeen.TryRemove(Path.GetFileName(folder), out _);
            _busyJournals.TryRemove(Path.GetFileName(folder), out _);
        }
        return left;
    }

    /// <summary>The team a backup belongs to (its journal's), or 0 when the journal cannot be read.</summary>
    public long BackupTeamId(string backupId) =>
        RestartJournals().FirstOrDefault(j => string.Equals(Path.GetFileName(j.Folder), backupId, StringComparison.Ordinal)).Manifest?.TeamId ?? 0;

    private (string Folder, RestartManifest Manifest) FindBackup(string backupId, long teamId, string team, bool allowGoneTeam = false)
    {
        var id = (backupId ?? "").Trim();
        // The id is a folder name under the restarts folder: never a path.
        if (id.Length == 0 || id.Any(c => c is '/' or '\\' or ':' || c < 0x20) || id is "." or "..")
            throw new TeamGitRefusal("no_such_backup", $"there is no backup '{backupId}'");
        var all = RestartJournals();
        var found = all.FirstOrDefault(j => string.Equals(Path.GetFileName(j.Folder), id, StringComparison.Ordinal));
        if (found.Folder is null) throw new TeamGitRefusal("no_such_backup", $"there is no backup '{backupId}'");
        if (found.Manifest is null)
            throw new TeamGitRefusal("no_such_backup", $"backup {id} cannot be read (its journal is missing or damaged). Nothing changed.");
        // A backup of a team that no longer exists belongs to nobody: any team's dialog may delete it (never put it back).
        if (found.Manifest.TeamId != teamId && !(allowGoneTeam && !TeamExists(found.Manifest.TeamId)))
            throw new TeamGitRefusal("no_such_backup", $"team {team} has no backup '{backupId}'");
        return (found.Folder, found.Manifest);
    }
    private static string Token(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static Task<RestartAnswer> AnswerAsync(RestartPlan plan, string kind, string? confirm)
    {
        var token = Token(kind + "\n" + JsonSerializer.Serialize(plan, RestartJson));
        if (confirm is null) return Task.FromResult(new RestartAnswer(plan, token, false));
        return Task.FromResult(new RestartAnswer(plan, token, !string.Equals(confirm, token, StringComparison.Ordinal)));
    }

    /// <summary>The member's clone row of the repository, after the refusals that need nothing else: no such member, the base branch, a run or open terminal, an unfinished restart.</summary>
    private async Task<RepoUser> RestartUserAsync(long teamId, string team, string shown, TeamRepo repo, string member,
        Func<CancellationToken, Task<string?>>? running, CancellationToken ct)
    {
        var user = RepoUsers(repo.Path).FirstOrDefault(u => u.TeamId == teamId && string.Equals(u.Member, (member ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                   ?? throw new TeamGitRefusal("no_such_member", $"{team} has no member {member} with a clone of {shown}");
        if (string.Equals(user.Branch, repo.BaseBranch, StringComparison.OrdinalIgnoreCase) || NeverPublished.Contains(user.Branch))
            throw new TeamGitRefusal("protected", $"{user.Branch} is the base branch: it is never started again");
        if (running is not null && await running(ct) is { } why)
            throw new TeamGitRefusal("running", $"{user.Member} is running ({why}), so its clone may still move: start the branch again after the run ends or the terminal is closed. Nothing changed.");
        if (UnfinishedRestartOf(teamId, user.Member, shown) is { } open)
            throw new TeamGitRefusal("unfinished", $"an earlier restart of {user.Member}'s {open.Branch} (backup {open.Id}) is not finished yet (it stopped at {open.Phase}): {RetryWords(user.Member)}. Nothing changed.");
        if (!_busyJournals.IsEmpty)
            throw new TeamGitRefusal("unfinished", "a restart's journal cannot be read just now (another program has it open): try again in a moment. Nothing changed.");
        return user;
    }

    private async Task<RestartPlan> RestartPlanLockedAsync(long teamId, string shown, TeamRepo repo, RepoUser user, RestoreTo? restore,
        CancellationToken ct, RestartManifest? backup = null)
    {
        var path = repo.Path;
        var branch = user.Branch;
        if (CloneIsLink(user.ClonePath) is { } link)
            throw new TeamGitRefusal("clone", $"{user.Member}'s clone cannot be moved: {link}. Nothing changed.");
        var baseSha = await RevAsync(path, "refs/heads/" + repo.BaseBranch, ct);
        var hasOrigin = await OriginUrlAsync(path, ct) is not null;
        var originBase = hasOrigin ? await RevAsync(path, "refs/remotes/origin/" + repo.BaseBranch, ct) : null;
        var start = originBase is not null && baseSha is not null && baseSha != originBase && await IsAncestorAsync(path, baseSha, originBase, ct) ? originBase : baseSha ?? originBase;
        var newSha = restore is null ? start : restore.TeamSha ?? restore.CloneSha;
        if (newSha is null) throw new TeamGitRefusal("no_base", $"{repo.BaseBranch} has no commit yet in {shown}: there is nothing to start from. Nothing changed.");
        if (await CheckedOutAnywhereAsync(path, branch, ct) is { } where)
            throw new TeamGitRefusal("checked_out", $"{branch} is checked out in {where}: its files would not follow, so it is left alone. Nothing changed.");

        var teamSha = await RevAsync(path, "refs/heads/" + branch, ct);
        var originSha = hasOrigin ? await RevAsync(path, "refs/remotes/origin/" + branch, ct) : null;
        var scratch = Path.Combine(Path.GetTempPath(), "yawble-restart-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            await Git.RunAsync(null, ct, "init", "-q", "--bare", scratch);
            var common = await Git.RunAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
            await File.WriteAllTextAsync(Path.Combine(scratch, "objects", "info", "alternates"), Path.Combine(common, "objects") + "\n", ct);
            var (cloneSha, headSha, cloneNote) = await ReadCloneForRestartAsync(user, branch, path, scratch, ct);

            var tips = new[] { cloneSha, headSha, teamSha, originSha }.OfType<string>().Distinct().ToList();
            var lost = new List<RestartCommit>();
            var count = 0;
            var seenAll = new List<string>();
            var failedTips = new List<string>();
            if (restore is null)
            {
                foreach (var tip in tips)
                {
                    var cherry = await Git.TryRunAsync(scratch, ["cherry", newSha, tip], ct);
                    if (cherry.ExitCode != 0)
                    {
                        failedTips.Add(Short(tip));
                        continue;
                    }
                    foreach (var line in cherry.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
                        if (line.StartsWith("+ ", StringComparison.Ordinal) && line[2..].Trim() is var sha && !seenAll.Contains(sha)) seenAll.Add(sha);
                }
                count = seenAll.Count;
                lost = await SubjectsAsync(scratch, seenAll.Take(MaxTidyCommits), ct);
            }
            else
            {
                var targets = new[] { restore.CloneSha, restore.TeamSha, restore.OriginSha }.OfType<string>().Distinct().ToList();
                if (backup is not null && File.Exists(Path.Combine(BranchRestartsRoot, backup.Id, RestartBundleFile)))
                    await Git.TryRunAsync(scratch, ["fetch", "-q", "--no-tags", Path.Combine(BranchRestartsRoot, backup.Id, RestartBundleFile), "+refs/*:refs/backup/*"], ct);
                var have = new List<string>();
                foreach (var t in targets) if ((await Git.TryRunAsync(scratch, ["cat-file", "-e", t + "^{commit}"], ct)).ExitCode == 0) have.Add(t);
                var seen = new List<string>();
                foreach (var tip in tips)
                {
                    var log = await Git.TryRunAsync(scratch, ["log", "--no-merges", "--format=%H", tip, .. have.Select(h => "^" + h), "--"], ct);
                    if (log.ExitCode == 0) seen.AddRange(log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
                }
                seen = [.. seen.Distinct(StringComparer.Ordinal)];
                count = seen.Count;
                lost = await SubjectsAsync(scratch, seen.Take(MaxTidyCommits), ct);
            }

            // Every lost commit counts, not only the listed ones: a branch that holds just an older one is named too.
            var alsoIn = new List<RestartAlsoIn>();
            var alsoInIncomplete = false;
            if (restore is null && seenAll.Count > 0)
            {
                var users = RepoUsers(path);
                // A commit only the clone has is not in the team repository: rev-list leaves it out instead of failing.
                var inTeamRepo = new List<string>();
                foreach (var chunk in seenAll.Chunk(200))
                {
                    var present = await Git.TryRunAsync(path, ["rev-list", "--no-walk=unsorted", "--ignore-missing", .. chunk, "--"], ct);
                    if (present.ExitCode == 0) inTeamRepo.AddRange(present.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
                }
                foreach (var chunk in inTeamRepo.Chunk(200))
                {
                    var held = await Git.TryRunAsync(path, ["for-each-ref", .. chunk.Select(s => "--contains=" + s), "--format=%(refname)", "refs/heads/"], ct);
                    if (held.ExitCode != 0)
                    {
                        alsoInIncomplete = true;
                        continue;
                    }
                    foreach (var r in held.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var name = r.Trim()["refs/heads/".Length..];
                        if (string.Equals(name, branch, StringComparison.Ordinal)) continue;
                        var who = users.FirstOrDefault(u => string.Equals(u.Branch, name, StringComparison.Ordinal))?.Member;
                        if (!alsoIn.Any(a => a.Branch == name)) alsoIn.Add(new RestartAlsoIn(who, name));
                    }
                }
            }

            var targetOrigin = restore is null ? newSha : restore.OriginSha;
            var pushes = PushesToOrigin(teamId);
            // Origin with no copy of the branch is left alone: a restart never creates one there. A restore changes origin only when
            // the restart it undoes did.
            var originWasChanged = backup is null || backup.OriginChanged;
            var originChanges = hasOrigin && pushes && originWasChanged && targetOrigin is not null && originSha is not null && originSha != targetOrigin;
            var originNote = !hasOrigin ? "There is no origin: only this computer changes."
                : !pushes ? "Pushing to origin is off for this team: only this computer changes."
                : !originWasChanged ? "Origin is left alone: that restart did not change it, so there is nothing to put back there."
                : originSha is null ? $"Origin has no copy of {branch}: origin is left alone."
                : targetOrigin is null ? "Origin's copy is left as it is."
                : originSha == targetOrigin ? "Origin's copy is already there."
                : $"Origin's copy: {Short(originSha)} -> {Short(targetOrigin)} (--force-with-lease on the commit last fetched).";
            long size = 0;
            try { if (Directory.Exists(user.ClonePath)) size = Ops.FolderWalk.Size(user.ClonePath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* counted as far as read */ }
            var backupPath = BranchRestartsRoot;
            var text = RestartText(shown, user, repo.BaseBranch, newSha, cloneSha, headSha, cloneNote, teamSha, originSha, originNote, lost, count, alsoIn, backupPath, size, restore, backup,
                failedTips, alsoInIncomplete);
            return new RestartPlan(shown, branch, user.Member, repo.BaseBranch, newSha, cloneSha, headSha, cloneNote, teamSha, originSha, originChanges,
                originNote, lost, count, alsoIn, backupPath, size, text) { RestoreTo = restore };
        }
        finally
        {
            DeleteScratchRepo(scratch);
        }
    }

    /// <summary>A reason the clone folder cannot be moved safely (it is a link or junction, or its .git is), else null.</summary>
    private static string? CloneIsLink(string clonePath)
    {
        if (!Directory.Exists(clonePath)) return null;
        if (Ops.PathLinks.IsLink(clonePath)) return "the clone folder is a link (or junction)";
        var gitDir = Path.Combine(clonePath, ".git");
        if (Path.Exists(gitDir) && Ops.PathLinks.IsLink(gitDir)) return "the clone's .git is a link (or junction)";
        return null;
    }

    /// <summary>
    /// The clone's tip of the branch (and, for a detached clone, its HEAD commit), fetched into the scratch repository from its
    /// .git folder: git never runs inside the clone. A clone that cannot be read (or has no folder) is a note, not a refusal.
    /// </summary>
    private async Task<(string? CloneSha, string? HeadSha, string? Note)> ReadCloneForRestartAsync(RepoUser user, string branch, string hostRepo, string scratch, CancellationToken ct)
    {
        if (!Directory.Exists(user.ClonePath) || !Directory.EnumerateFileSystemEntries(user.ClonePath).Any())
            return (null, null, $"{user.Member} has no clone folder with files in it");
        if (CloneGitDirProblem(user.ClonePath) is { } problem)
            return (null, null, $"{user.Member}'s clone cannot be read ({problem}); it is kept whole in the backup");
        var gitDir = Path.Combine(user.ClonePath, ".git");
        var detached = Concierge.CloneHead.Read(gitDir)?.Detached;
        var refs = new List<string> { "refs/heads/" + branch };
        if (detached is not null) refs.Add("HEAD");
        var listed = await Git.FetchLocalAsync(hostRepo, ["ls-remote", StrictUploadPack, "--", gitDir, .. refs], ct);
        if (listed.ExitCode != 0) return (null, null, GitCouldNotReadClone(user, "ls-remote", listed.Stderr));
        string? cloneSha = null, headSha = null;
        foreach (var line in listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 2);
            if (parts.Length != 2) continue;
            if (parts[1].Trim() == "refs/heads/" + branch) cloneSha = parts[0].Trim();
            else if (parts[1].Trim() == "HEAD") headSha = parts[0].Trim();
        }
        var specs = new List<string>();
        if (cloneSha is not null) specs.Add($"+refs/heads/{branch}:{RestartCloneRefs}branch");
        if (headSha is not null) specs.Add($"+HEAD:{RestartCloneRefs}head");
        if (specs.Count > 0)
        {
            var fetched = await Git.FetchLocalAsync(scratch,
                ["fetch", "-q", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", StrictUploadPack, "--", gitDir, .. specs], ct);
            if (fetched.ExitCode != 0) return (null, null, GitCouldNotReadClone(user, "fetch", fetched.Stderr));
        }
        var note = cloneSha is null ? $"{user.Member}'s clone has no branch {branch}" : null;
        if (detached is not null) note = (note is null ? "" : note + "; ") + $"the clone is on a detached HEAD at {Short(detached)}";
        return (cloneSha, headSha, note);
    }

    /// <summary>
    /// The note for a clone git could not read. Git's own text (it can hold a process number or a path that changes from one call to the
    /// next) goes to the log only: the plan and its token hold a fixed sentence, so the token fits again on the yes.
    /// </summary>
    private string GitCouldNotReadClone(RepoUser user, string step, string gitError)
    {
        _log?.Invoke($"{user.Member}: the clone cannot be read by git ({step}): {gitError.Trim()}");
        return $"{user.Member}'s clone cannot be read by git; it is kept whole in the backup";
    }

    private async Task<List<RestartCommit>> SubjectsAsync(string repo, IEnumerable<string> shas, CancellationToken ct)
    {
        var list = new List<RestartCommit>();
        foreach (var sha in shas)
        {
            var r = await Git.TryRunAsync(repo, ["log", "--no-walk", "--format=%s", sha], ct);
            list.Add(new RestartCommit(sha, r.ExitCode == 0 ? r.Stdout.Split('\n')[0].Trim() : ""));
        }
        return list;
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB" : bytes >= 1L << 10 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} bytes";

    private string RestartText(string repo, RepoUser user, string baseBranch, string newSha, string? cloneSha, string? headSha, string? cloneNote,
        string? teamSha, string? originSha, string originNote, IReadOnlyList<RestartCommit> lost, int lostCount, IReadOnlyList<RestartAlsoIn> alsoIn,
        string backupPath, long size, RestoreTo? restore, RestartManifest? backup, IReadOnlyList<string> failedComparisons, bool alsoInIncomplete)
    {
        var b = new StringBuilder();
        string Sha(string? s) => s is null ? "none" : Short(s);
        if (restore is null)
            b.Append($"Start {user.Member}'s branch {user.Branch} in {repo} again from {baseBranch} ({Short(newSha)}). ");
        else
            b.Append($"Put {user.Member}'s old branch {user.Branch} in {repo} back (backup {backup?.Id}, {backup?.At}). ");
        b.Append($"The clone is at {Sha(cloneSha)}, the team's copy at {Sha(teamSha)} and origin's at {Sha(originSha)}. ");
        if (headSha is not null) b.Append($"The clone's HEAD is at {Short(headSha)}. ");
        if (cloneNote is not null) b.Append(cloneNote[..1].ToUpperInvariant() + cloneNote[1..] + ". ");
        b.Append(originNote).Append(' ');
        if (restore is not null)
            b.Append($"The clone folder comes back as it was (at {Sha(restore.CloneSha)}) and the team's copy goes back to {Sha(restore.TeamSha)}; what {user.Member} has now is kept in a backup of its own, so this can be undone. ");
        if (lostCount > 0)
            b.Append(restore is null
                ? $"{lostCount} commit{(lostCount == 1 ? "" : "s")} with no equivalent in {baseBranch} would no longer be on the branch{(lostCount > MaxTidyCommits ? $" (the first {MaxTidyCommits} are listed)" : "")}. "
                : $"{lostCount} commit{(lostCount == 1 ? "" : "s")} made since would no longer be on the branch (kept in the backup of the current clone). ");
        else if (restore is null && failedComparisons.Count == 0)
            b.Append($"No commit without an equivalent in {baseBranch} was found. Merge commits are not listed. ");
        else if (restore is not null)
            b.Append("No commit made since would be lost. ");
        if (failedComparisons.Count > 0)
            b.Append($"git could not compare {string.Join(", ", failedComparisons)} with {baseBranch}, so commits there may be missing from this list; they are kept in the backup. ");
        if (alsoInIncomplete)
            b.Append("git could not list every branch that holds these commits, so the list of other branches that hold them may be incomplete. ");
        if (alsoIn.Count > 0)
            b.Append("These branches hold some of those commits, and a merge from them brings the commits back: "
                + string.Join(", ", alsoIn.Select(a => a.Member is null ? a.Branch : $"{a.Branch} ({a.Member})")) + ". ");
        if (restore is null)
            b.Append("Files that were not committed are kept in the backup only. ");
        if (restore is null)
            b.Append($"The clone folder ({FormatSize(size)}) is moved whole into a backup folder under {backupPath}, and the restart makes a new clone from {Short(newSha)}.");
        else
            b.Append($"The clone folder {user.Member} has now ({FormatSize(size)}) is moved whole into a backup folder of its own under {backupPath}, and the old clone folder comes back.");
        return b.ToString();
    }
}
