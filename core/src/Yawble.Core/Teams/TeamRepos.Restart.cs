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
public sealed record BackupDeletePlan(string Text, long SizeBytes, string Token, bool Stale);

/// <summary>A backup folder (the journal of one restart), as the list shows it.</summary>
public sealed record BranchBackup(string Id, string Repo, string Branch, string Member, string At, string Path, long SizeBytes,
    string? CloneSha, string? TeamSha, string? OriginSha, string State, bool CanRestore, string? WhyNot);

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
            RestartManifest? manifest = null;
            try
            {
                var file = Path.Combine(dir, RestartManifestFile);
                if (File.Exists(file)) manifest = JsonSerializer.Deserialize<RestartManifest>(File.ReadAllText(file), RestartJson);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { /* listed as unreadable */ }
            list.Add((dir, manifest));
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
    /// changes nothing. A matching token is refused (code <c>not_built</c>): the action itself is not built yet. Refused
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
            var answer = await AnswerAsync(plan, "restart", confirm, built: true);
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
            string? whyNot = null;
            if (!done) whyNot = $"the restart is not finished (it stopped at {m.Phase}); the app finishes it by itself";
            else if (m.CloneSha is not null && !Directory.Exists(Path.Combine(folder, RestartCloneFolder))) whyNot = "the old clone folder is no longer in the backup";
            list.Add(new BranchBackup(id, m.Repo, m.Branch, m.Member, m.At, folder, size, m.CloneSha, m.TeamSha, m.OriginSha,
                done ? "ready" : "unfinished", whyNot is null, whyNot));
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
        var (folder, m) = FindBackup(backupId, teamId, team);
        var repoName = m.Repo == MainRepoName ? null : m.Repo;
        var repo = await GitRepoAsync(teamId, team, repoName, ct);
        return await WithTeamLock(teamId, async () =>
        {
            if (m.Phase != RestartPhases.Done)
                throw new TeamGitRefusal("unfinished", $"the restart of {m.Branch} (backup {m.Id}) is not finished yet (it stopped at {m.Phase}): the app finishes it by itself. Nothing changed.");
            if (m.CloneSha is not null && !Directory.Exists(Path.Combine(folder, RestartCloneFolder)))
                throw new TeamGitRefusal("no_way_back", $"backup {m.Id} no longer holds the old clone folder, so the branch cannot be put back. Nothing changed.");
            if (m.TeamSha is null && m.CloneSha is null)
                throw new TeamGitRefusal("no_way_back", $"backup {m.Id} holds no commit of {m.Branch}. Nothing changed.");
            var user = await RestartUserAsync(teamId, team, m.Repo, repo, m.Member, running, ct);
            var plan = await RestartPlanLockedAsync(teamId, m.Repo, repo, user, new RestoreTo(m.CloneSha, m.TeamSha, m.OriginSha), ct, m);
            return await AnswerAsync(plan, "restore:" + m.Id, confirm);
        }, ct);
    }

    /// <summary>What deleting the backup removes: its size, and the way back it takes with it. With <paramref name="confirm"/> as the others.</summary>
    public BackupDeletePlan GitBranchBackupDeletePlan(long teamId, string team, string backupId, string? confirm)
    {
        var (folder, m) = FindBackup(backupId, teamId, team);
        long size = 0;
        try { size = Ops.FolderWalk.Size(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a folder being changed */ }
        if (m.Phase != RestartPhases.Done)
            throw new TeamGitRefusal("unfinished", $"the restart of {m.Branch} (backup {m.Id}) is not finished yet (it stopped at {m.Phase}): its folder is needed to finish it. Nothing changed.");
        var text = $"Delete the backup of {m.Member}'s {m.Branch} in {m.Repo} made {m.At}: {FormatSize(size)} in {folder}. "
            + "The old commits and the old clone folder are gone for good, and the branch cannot be put back afterwards.";
        var token = Token("delete:" + m.Id + "\n" + text + "\n" + size.ToString(CultureInfo.InvariantCulture));
        var stale = confirm is not null && !string.Equals(confirm, token, StringComparison.Ordinal);
        if (confirm is not null && !stale) throw new TeamGitRefusal("not_built", NotBuilt);
        return new BackupDeletePlan(text, size, token, stale);
    }

    /// <summary>The team a backup belongs to (its journal's), or 0 when the journal cannot be read.</summary>
    public long BackupTeamId(string backupId) =>
        RestartJournals().FirstOrDefault(j => string.Equals(Path.GetFileName(j.Folder), backupId, StringComparison.Ordinal)).Manifest?.TeamId ?? 0;

    private const string NotBuilt = "putting a branch back and deleting a backup are not built yet: nothing was changed";

    private (string Folder, RestartManifest Manifest) FindBackup(string backupId, long teamId, string team)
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
        if (found.Manifest.TeamId != teamId) throw new TeamGitRefusal("no_such_backup", $"team {team} has no backup '{backupId}'");
        return (found.Folder, found.Manifest);
    }

    private static string Token(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static Task<RestartAnswer> AnswerAsync(RestartPlan plan, string kind, string? confirm, bool built = false)
    {
        var token = Token(kind + "\n" + JsonSerializer.Serialize(plan, RestartJson));
        if (confirm is null) return Task.FromResult(new RestartAnswer(plan, token, false));
        if (!string.Equals(confirm, token, StringComparison.Ordinal)) return Task.FromResult(new RestartAnswer(plan, token, true));
        if (built) return Task.FromResult(new RestartAnswer(plan, token, false));
        throw new TeamGitRefusal("not_built", NotBuilt);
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
            throw new TeamGitRefusal("unfinished", $"an earlier restart of {user.Member}'s {open.Branch} (backup {open.Id}) is not finished yet (it stopped at {open.Phase}): the app finishes it by itself. Nothing changed.");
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
                        failedTips.Add("the branches that hold them");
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
            // Origin with no copy of the branch is left alone: a restart never creates one there.
            var originChanges = hasOrigin && pushes && targetOrigin is not null && originSha is not null && originSha != targetOrigin;
            var originNote = !hasOrigin ? "There is no origin: only this computer changes."
                : !pushes ? "Pushing to origin is off for this team: only this computer changes."
                : originSha is null ? $"Origin has no copy of {branch}: origin is left alone."
                : targetOrigin is null ? "Origin's copy is left as it is."
                : originSha == targetOrigin ? "Origin's copy is already there."
                : $"Origin's copy: {Short(originSha)} -> {Short(targetOrigin)} (--force-with-lease on the commit last fetched).";
            long size = 0;
            try { if (Directory.Exists(user.ClonePath)) size = Ops.FolderWalk.Size(user.ClonePath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* counted as far as read */ }
            var backupPath = BranchRestartsRoot;
            var text = RestartText(shown, user, repo.BaseBranch, newSha, cloneSha, headSha, cloneNote, teamSha, originSha, originNote, lost, count, alsoIn, backupPath, size, restore, backup,
                failedTips);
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
        if (listed.ExitCode != 0) return (null, null, $"{user.Member}'s clone cannot be read ({listed.Stderr.Trim()}); it is kept whole in the backup");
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
            if (fetched.ExitCode != 0) return (null, null, $"{user.Member}'s clone cannot be read ({fetched.Stderr.Trim()}); it is kept whole in the backup");
        }
        var note = cloneSha is null ? $"{user.Member}'s clone has no branch {branch}" : null;
        if (detached is not null) note = (note is null ? "" : note + "; ") + $"the clone is on a detached HEAD at {Short(detached)}";
        return (cloneSha, headSha, note);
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
        string backupPath, long size, RestoreTo? restore, RestartManifest? backup, IReadOnlyList<string> failedComparisons)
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
            b.Append($"Each copy gets its old commit back (clone {Sha(restore.CloneSha)}, team {Sha(restore.TeamSha)}, origin {Sha(restore.OriginSha)}); what {user.Member} made since is kept in a backup of its own. ");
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
