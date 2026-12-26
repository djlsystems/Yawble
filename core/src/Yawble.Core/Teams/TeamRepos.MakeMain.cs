using System.Globalization;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>What Make main did: the new main repository, and what became of the old one.</summary>
/// <param name="Name">The added repository that is the main one now.</param>
/// <param name="Path">Its folder.</param>
/// <param name="OldName">The old main repository's name as an added repository, or null when it was removed.</param>
/// <param name="OldPath">The old main repository's folder.</param>
/// <param name="Left">Folders that could not be deleted (old clones, the removed old main), each with the reason.</param>
public sealed record MakeMainResult(string Name, string Path, string? OldName, string OldPath, IReadOnlyList<string> Left)
{
    public bool OldRemoved => OldName is null;
}

/// <summary>
/// Make main: an added (writable) repository becomes the team's main repository (the runs' working folder, the team
/// branch, the base branch, its pull request and provider settings), and the old main becomes an added repository, or is
/// removed when it is the empty repository the app made (<see cref="UnusedAppMadeAsync"/>). Nothing of the work is lost:
/// every branch stays in the repository it is in, and the members' clones are made again from the new main at their next
/// run. Refused (<see cref="TeamGitRefusal"/>) while a member runs (<c>running</c>), and when a member's clone has commits
/// the team's repository does not have yet (<c>unmerged</c>).
/// <para>
/// The unused app-made main: the repository the app made for a team (it was given no folder), still with nothing of its
/// own (one commit, no team branch, no origin, nothing changed in its folder) while the team works in an added writable
/// repository. The Git dialog opens on the added one and shows the empty one only when asked; the tidy plan leaves it out.
/// </para>
/// </summary>
public sealed partial class TeamRepos
{
    /// <summary>
    /// Whether the team's main repository is the unused app-made one AND the team has a writable added repository (whose
    /// folder is there): the Git dialog hides the main one then, and the tidy plan leaves it out. Read-only git only.
    /// </summary>
    public async Task<bool> MainIsUnusedAppMadeAsync(long teamId, string team, CancellationToken ct = default)
    {
        if (RepoOf(teamId) is not { } main) return false;
        if (!ExtrasOf(teamId).Any(e => e.Writable && Directory.Exists(e.Path))) return false;
        return await UnusedAppMadeAsync(main, team, ct);
    }

    /// <summary>
    /// Whether a main repository is the app-made one with no work of its own: made by the app at the team's own folder, no
    /// origin, no team branch, at most one commit on all of its refs, and nothing changed or added in its folder.
    /// </summary>
    private async Task<bool> UnusedAppMadeAsync(TeamRepo main, string team, CancellationToken ct)
    {
        if (!main.Managed || !string.Equals(NormalPath(main.Path), NormalPath(DefaultRepoPath(team)), PathComparison)) return false;
        if (!Directory.Exists(Path.Combine(main.Path, ".git"))) return false;
        try
        {
            if (await OriginUrlAsync(main.Path, ct) is not null) return false;
            if (await RevAsync(main.Path, "refs/heads/" + TeamBranchFor(team), ct) is not null) return false;
            var count = await Git.TryRunAsync(main.Path, ["rev-list", "--count", "--all"], ct);
            if (count.ExitCode != 0 || !int.TryParse(count.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > 1) return false;
            var status = await Git.TryRunAsync(main.Path, ["status", "--porcelain", "--untracked-files=all"], ct);
            return status.ExitCode == 0 && status.Stdout.Trim().Length == 0;
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What Make main would change, one line each, as the window asks the person. Changes nothing.</summary>
    public async Task<IReadOnlyList<string>> MakeMainPreviewAsync(long teamId, string team, string name, CancellationToken ct = default)
    {
        var (main, extra) = MakeMainSubjects(teamId, team, name);
        return await WithTeamLock(teamId, async () => (await PlanMakeMainLockedAsync(teamId, team, main, extra, ct)).Lines, ct);
    }

    private sealed record MakeMainPlan(string? OldName, IReadOnlyList<string> Lines);

    private (TeamRepo Main, ExtraRepo Extra) MakeMainSubjects(long teamId, string team, string name)
    {
        var main = RepoOf(teamId) ?? throw new ArgumentException($"team {team} has no main repository yet (it is made at the team's first run)");
        var extra = ExtrasOf(teamId).FirstOrDefault(e => string.Equals(e.Name, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"team {team} has no added repository named {name}");
        if (!extra.Writable) throw new ArgumentException($"{extra.Name} is a read-only reference: only a writable repository can be the main one");
        if (!Directory.Exists(extra.Path)) throw new ArgumentException($"{extra.Name}'s folder {extra.Path} is not there");
        return (main, extra);
    }

    private async Task<MakeMainPlan> PlanMakeMainLockedAsync(long teamId, string team, TeamRepo main, ExtraRepo extra, CancellationToken ct)
    {
        var teamBranch = TeamBranchFor(team);
        var lines = new List<string>
        {
            $"{extra.Name} ({extra.Path}) becomes the main repository: members' runs work in it, from its base branch {extra.BaseBranch}.",
        };
        lines.Add(await RevAsync(extra.Path, "refs/heads/" + teamBranch, ct) is { } tip
            ? $"The team branch {teamBranch} is the one in {extra.Name} (at {Short(tip)})."
            : $"{extra.Name} has no team branch yet: the Manager makes {teamBranch} there when it merges accepted work.");
        var prs = NoPullRequests(teamId, extra.Name) ? "never" : "auto";
        var origin = await OriginUrlAsync(extra.Path, ct);
        lines.Add($"Its pull request setting ({prs}) and provider settings come with it; pushing to origin stays {(PushesToOrigin(teamId) ? "on" : "off")} "
                  + (origin is null ? "(it has no origin)." : $"(origin {PersonGitPush.Redact(origin)})."));
        string? oldName = null;
        if (await UnusedAppMadeAsync(main, team, ct))
            lines.Add($"The current main repository ({main.Path}) is the empty one the app made, with no work of its own: it is removed.");
        else
        {
            oldName = OldMainName(teamId, team, main, await OriginUrlAsync(main.Path, ct), extra.Name);
            lines.Add($"The current main repository ({main.Path}) stays as an added writable repository named {oldName}, with its branches as they are.");
        }
        lines.Add("Every member branch and the team branch stay where they are. Members' clones are made again from the new main at their next run.");
        return new MakeMainPlan(oldName, lines);
    }

    /// <summary>A name for the old main as an added repository: its origin's or folder's (the team's for the app-made one), never "main", not taken.</summary>
    private string OldMainName(long teamId, string team, TeamRepo main, string? origin, string becomingMain)
    {
        var stem = origin is not null ? SuggestRepoName(origin) : main.Managed ? SuggestRepoName(team) : SuggestRepoName(main.Path);
        if (string.Equals(stem, MainRepoName, StringComparison.OrdinalIgnoreCase)) stem = "previous-main";
        var taken = ExtrasOf(teamId).Select(e => e.Name).Where(n => !string.Equals(n, becomingMain, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = stem;
        for (var i = 2; taken.Contains(candidate); i++)
        {
            var suffix = "-" + i.ToString(CultureInfo.InvariantCulture);
            candidate = stem[..Math.Min(stem.Length, 40 - suffix.Length)] + suffix;
        }
        return candidate;
    }

    /// <summary>
    /// Makes the added repository <paramref name="name"/> the team's main one. <paramref name="running"/> answers, under the
    /// team's lock, which members are running (refused with code <c>running</c> when any is). Every member's clone of the old
    /// main and of <paramref name="name"/> must have nothing the repository lacks (refused with code <c>unmerged</c>, naming
    /// the member and branch). The clones are then moved aside and deleted, and are made again from the new main at each
    /// member's next run.
    /// </summary>
    public async Task<MakeMainResult> MakeMainAsync(long teamId, string team, string name,
        Func<CancellationToken, Task<IReadOnlyList<string>>> running, CancellationToken ct = default)
    {
        var atWindow = Connections.ConnectionService.AtWindow;
        var (main, extra) = MakeMainSubjects(teamId, team, name);
        return await WithTeamLock(teamId, async () =>
        {
            var busy = await running(ct);
            if (busy.Count > 0)
                throw new TeamGitRefusal("running", $"{string.Join(", ", busy)} {(busy.Count == 1 ? "is" : "are")} running: make {extra.Name} the main repository when they have finished. Nothing changed.");

            // The clone records and the repositories' roles change here: an unfinished restart (or restore) finishes against the repository
            // and clone record it was made with, so it is finished first.
            if (OpenRestarts(teamId).FirstOrDefault() is { } openRestart)
                throw new TeamGitRefusal("unfinished", $"{OpenRestartWords(openRestart)}: make {extra.Name} the main repository after it is finished. Nothing changed.");

            var members = TeamMembers(teamId);
            var clones = new List<(string Member, string RepoLabel, string RepoPath, string Clone)>();
            foreach (var (_, member) in members)
            {
                clones.Add((member, "the main repository", main.Path, Path.Combine(MemberRoot(team, member), "repo")));
                clones.Add((member, extra.Name, extra.Path, ExtraClonePath(team, member, extra.Name)));
            }
            var unmerged = new List<string>();
            foreach (var c in clones.Where(c => Directory.Exists(c.Clone)))
                unmerged.AddRange(await UnmergedInCloneAsync(c.Member, c.RepoLabel, c.RepoPath, c.Clone, ct));
            if (unmerged.Count > 0)
                throw new TeamGitRefusal("unmerged", $"{string.Join("; ", unmerged)}. Let the member's next run bring the work in (or use Tidy branches), then try again. Nothing changed.");

            var plan = await PlanMakeMainLockedAsync(teamId, team, main, extra, ct);

            // The clones go aside first, all or none: a clone left in place would be used as it is at the next run.
            var stamp = _clock.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var aside = new List<(string From, string To)>();
            try
            {
                foreach (var c in clones.Where(c => Directory.Exists(c.Clone)))
                {
                    var to = c.Clone + ".before-make-main-" + stamp;
                    Directory.Move(c.Clone, to);
                    aside.Add((c.Clone, to));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                foreach (var (from, to) in Enumerable.Reverse(aside))
                {
                    try { Directory.Move(to, from); }
                    catch (Exception back) when (back is IOException or UnauthorizedAccessException) { _log?.Invoke($"team {team}: {to} could not be moved back to {from}: {back.Message}"); }
                }
                throw new TeamGitRefusal("in_use", $"a member's clone could not be moved aside ({e.Message}); close what has it open and try again. Nothing changed.");
            }

            var oldSource = plan.OldName is not null && AppCloned(main.Path) && await OriginUrlAsync(main.Path, ct) is { } url ? PersonGitPush.Redact(url) : null;
            string oldStored;
            using (var sc = Open()) oldStored = StoredRepoPath(sc, teamId, main.Path);
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                c.Exec(tx, "UPDATE team_repos SET path = $p, managed = 0, base_branch = $b WHERE team_id = $t;",
                    ("$p", extra.Path), ("$b", extra.BaseBranch), ("$t", teamId));
                c.Exec(tx, "DELETE FROM team_extra_repos WHERE team_id = $t AND name = $n;", ("$t", teamId), ("$n", extra.Name));
                if (plan.OldName is { } oldName)
                    c.Exec(tx, "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, source, created_at) VALUES ($t, $n, $p, 1, $b, $s, $c);",
                        ("$t", teamId), ("$n", oldName), ("$p", oldStored), ("$b", main.BaseBranch), ("$s", (object?)oldSource ?? DBNull.Value), ("$c", Now()));
                // Every clone record of the two repositories: the clones are made again at each member's next run.
                c.Exec(tx, "DELETE FROM member_clones WHERE member_id IN (SELECT id FROM members WHERE team_id = $t);", ("$t", teamId));
                c.Exec(tx, "DELETE FROM member_extra_clones WHERE repo_name = $n COLLATE NOCASE AND member_id IN (SELECT id FROM members WHERE team_id = $t);",
                    ("$n", extra.Name), ("$t", teamId));
                // The settings keyed by repository name move with the repositories: the added one's become main's, main's the old one's.
                foreach (var table in new[] { "team_repo_hosts", "team_repo_pull_requests" })
                {
                    const string swap = "\u0001make-main";
                    c.Exec(tx, $"DELETE FROM {table} WHERE team_id = $t AND repo = $s;", ("$t", teamId), ("$s", swap));
                    c.Exec(tx, $"UPDATE {table} SET repo = $s WHERE team_id = $t AND repo = $m COLLATE NOCASE;", ("$s", swap), ("$t", teamId), ("$m", MainRepoName));
                    c.Exec(tx, $"UPDATE {table} SET repo = $m WHERE team_id = $t AND repo = $n COLLATE NOCASE;", ("$m", MainRepoName), ("$t", teamId), ("$n", extra.Name));
                    if (plan.OldName is { } kept)
                        c.Exec(tx, $"UPDATE {table} SET repo = $k WHERE team_id = $t AND repo = $s;", ("$k", kept), ("$t", teamId), ("$s", swap));
                    else
                        c.Exec(tx, $"DELETE FROM {table} WHERE team_id = $t AND repo = $s;", ("$t", teamId), ("$s", swap));
                }
                // "main" and the added repository's name now lead to the other folder; the old main's new name is one no program could use before.
                ProgramsLeadElsewhere(c, tx, teamId, atWindow, MainRepoName, extra.Name, plan.OldName);
                tx.Commit();
            }

            var left = new List<string>();
            foreach (var (_, to) in aside) DeleteTreeQuietly(to, left);
            DeleteTreeQuietly(ExtraSharedPath(team, extra.Name), left);
            if (plan.OldName is null && string.Equals(NormalPath(main.Path), NormalPath(DefaultRepoPath(team)), PathComparison))
                DeleteTreeQuietly(main.Path, left);
            try
            {
                // The members' shared view follows the new main (its old branches are pruned; the old main's, when kept,
                // get their own view at the next run).
                await UpdateSharedAtAsync(SharedRepoPath(team), extra.Path, extra.BaseBranch, ct);
            }
            catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
            {
                left.Add($"{SharedRepoPath(team)}: not brought up to date yet ({e.Message}); the next run does it");
            }
            _log?.Invoke($"team {team}: {extra.Name} ({extra.Path}) is the main repository now; the old main ({main.Path}) "
                         + (plan.OldName is { } n2 ? $"is the added repository {n2}" : "was the empty app-made one and is removed"));
            return new MakeMainResult(extra.Name, extra.Path, plan.OldName, main.Path, left);
        }, ct);
    }

    /// <summary>The team's members (id, name).</summary>
    private List<(long Id, string Name)> TeamMembers(long teamId)
    {
        using var c = Open();
        using var cmd = c.Command("SELECT id, name FROM members WHERE team_id = $t ORDER BY id;", ("$t", teamId));
        using var r = cmd.ExecuteReader();
        var list = new List<(long, string)>();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetString(1)));
        return list;
    }

    /// <summary>
    /// Each branch of a member's clone with a commit no ref of the repository at <paramref name="repoPath"/> has: one line
    /// each, naming the member and the branch. A clone that cannot be read is one line too (its work cannot be checked).
    /// No git runs in the clone: its branches are listed with ls-remote through the strict upload-pack.
    /// </summary>
    private async Task<IReadOnlyList<string>> UnmergedInCloneAsync(string member, string repoLabel, string repoPath, string clonePath, CancellationToken ct)
    {
        if (!Directory.EnumerateFileSystemEntries(clonePath).Any()) return [];
        if (CloneGitDirProblem(clonePath) is { } problem) return [$"{member}'s clone of {repoLabel} cannot be read ({problem})"];
        var listed = await Git.FetchLocalAsync(repoPath, ["ls-remote", StrictUploadPack, "--heads", "--", Path.Combine(clonePath, ".git")], ct);
        if (listed.ExitCode != 0) return [$"{member}'s clone of {repoLabel} cannot be read ({listed.Stderr.Trim()})"];
        var lines = new List<string>();
        foreach (var line in listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('\t', 2);
            if (parts.Length != 2 || !parts[1].StartsWith("refs/heads/", StringComparison.Ordinal)) continue;
            var (sha, branch) = (parts[0], parts[1]["refs/heads/".Length..]);
            var has = await Git.TryRunAsync(repoPath, ["for-each-ref", "--count=1", "--format=%(refname)", "--contains", sha], ct);
            if (has.ExitCode != 0 || has.Stdout.Trim().Length == 0)
                lines.Add($"{member}'s clone of {repoLabel} has commits on {branch} that are not in the team's repository");
        }
        return lines;
    }
}
