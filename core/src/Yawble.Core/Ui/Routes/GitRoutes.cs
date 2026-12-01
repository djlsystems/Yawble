using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The Git dialog and the commit view: the team repository's status, the person's buttons (fetch, bring current, merge,
/// sync, ask the team, delete branches, realign a branch), and the reads behind them (the tidy plan, commits, the Merge
/// and Delete previews, web links).
/// </summary>
internal sealed class GitRoutes(BusEngine engine, TerminalHub terminals) : BusRoutes(engine)
{
    /// <summary>{ teamId, team (id or name), repo? (an extra's name; absent: main), kind, commit?, branch?, file?, from?, to?, pr? } -> { url: string|null }.</summary>
    public const string WebLinkMethod = "git.webLink";

    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("git.webLink", async (p, ct) => await WebLinkAsync(p, ct));
        // "repo": one of the team's writable extra repositories by name (0022); absent, the main one.
        routes.Read("git.status", async (p, ct) => await GitAsync(p, (r, id, name) => r.GitStatusAsync(id, name, ct, p.OptStr("repo")), ct));
        routes.Change("git.fetch", async (p, ct) => await GitAsync(p, (r, id, name) => r.GitFetchAsync(id, name, ct, p.OptStr("repo")), ct));
        routes.Change("git.bringCurrent", async (p, ct) => await GitAsync(p, (r, id, name) => r.GitBringBaseCurrentAsync(id, name, ct, p.OptStr("repo")), ct));
        routes.Change("git.merge", async (p, ct) => await GitAsync(p, (r, id, name) => r.GitMergeTeamToBaseAsync(id, name, ct, p.OptStr("repo")), ct));
        routes.Change("git.sync", async (p, ct) => await GitAsync(p, (r, id, name) => r.SyncNowAsync(id, name, ct), ct));
        routes.Change("git.askTeam", async (p, ct) => await AskTeamAsync(p.Long("teamId"), ct, p.OptStr("repo")));
        routes.Change("git.deleteBranches", async (p, ct) => await DeleteBranchesAsync(p, ct));
        routes.Read("git.tidyPlan", async (p, ct) => await TidyPlanAsync(p, ct));
        routes.Change("git.branchRealign", async (p, ct) => await BranchRealignAsync(p, ct));
        // The commit view: reads only.
        routes.Read("git.commitShow", async (p, ct) => await CommitShowAsync(p, ct));
        routes.Read("git.commitDiff", async (p, ct) => await CommitDiffAsync(p, ct));
        routes.Read("git.commitsResolve", async (p, ct) => await CommitsResolveAsync(p, ct));
        // The commits behind a count, and the previews of Merge to main and Delete: reads only.
        routes.Read("git.commitRange", async (p, ct) => await CommitRangeAsync(p, ct));
        routes.Read("git.mergePreview", async (p, ct) => await MergePreviewAsync(p, ct));
        routes.Read("git.mergeDiff", async (p, ct) => await MergeDiffAsync(p, ct));
        routes.Read("git.deletePreview", async (p, ct) => await DeletePreviewAsync(p, ct));
    }

    private async Task<(Teams.TeamRepos Repos, TeamSummary Team)> GitTeamAsync(long teamId, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("no_repositories", "this core has no team repositories (no app data folder)");
        var team = (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        return (repos, team);
    }

    private async Task<JsonNode?> GitAsync<T>(RpcArgs p, Func<Teams.TeamRepos, long, string, Task<T>> action, CancellationToken ct)
    {
        var (repos, team) = await GitTeamAsync(p.Long("teamId"), ct);
        try
        {
            return S(await action(repos, team.Id, team.Name));
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException)
        {
            throw new RpcException("git_failed", e.Message);
        }
    }

    /// <summary>
    /// git.deleteBranches {teamId, repo?, branches, remote, unmergedOk?, confirm?}, two-step like the Concierge's
    /// git_branches_delete. Without confirm: {plan, token, empty}, nothing changed. With confirm: the plan is made again and
    /// run only when its key is the token shown, {result}; otherwise error "stale" (show the plan again).
    /// </summary>
    private async Task<JsonNode?> DeleteBranchesAsync(RpcArgs p, CancellationToken ct)
    {
        static List<string> Names(RpcArgs p, string key) =>
            (p[key] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).Distinct().ToList();
        var branches = Names(p, "branches");
        // An empty list would mean "every merged branch" to the planner: the dialog always names them.
        if (branches.Count == 0) throw new RpcException("bad_params", "name the branches to delete");
        var (repos, team) = await GitTeamAsync(p.Long("teamId"), ct);
        var members = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member.Name).ToList();
        Teams.TeamGitDelete done;
        try
        {
            done = await repos.GitDeleteBranchesAsync(team.Id, team.Name, members, p.OptStr("repo"), branches, p.Flag("remote"), Names(p, "unmergedOk"), p.OptStr("confirm"), ct);
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        if (done.Stale) throw new RpcException("stale", "The branches changed since the list was shown; nothing was deleted. Look at the new list and confirm again.");
        return done.Result is { } result
            ? new JsonObject { ["result"] = result }
            : new JsonObject { ["plan"] = done.Plan, ["token"] = done.Token, ["empty"] = done.Empty };
    }

    /// <summary>The team of a tidy call, by teamId (as every git RPC) or by its name (team).</summary>
    private async Task<(Teams.TeamRepos Repos, TeamSummary Team)> TidyTeamAsync(RpcArgs p, CancellationToken ct)
    {
        if (p.OptLong("teamId") is { } id) return await GitTeamAsync(id, ct);
        var name = p.OptStr("team") ?? throw new RpcException("bad_params", "teamId (or team) is required");
        var team = (await bus.TeamsAsync(ct)).FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                   ?? throw new RpcException("no_such_team", $"there is no team '{name}'");
        return await GitTeamAsync(team.Id, ct);
    }

    /// <summary>
    /// git.tidyPlan {teamId | team} -> {repos:[{repo, branches:[{name, where:[local|origin|clone:&lt;member&gt;], class, proof?,
    /// commits?[{sha,subject}], teamSha?, cloneSha?, member?}], notes?}]}. Reads only.
    /// </summary>
    private async Task<JsonNode?> TidyPlanAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        Teams.TeamGitTidyPlan plan;
        try
        {
            plan = await repos.GitTidyPlanAsync(team.Id, team.Name, ct);
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException or IOException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        return TidyPlanJson(plan);
    }

    /// <summary>The tidy plan in the window's contract (git.tidyPlan): absent optional fields are left out.</summary>
    public static JsonObject TidyPlanJson(Teams.TeamGitTidyPlan plan)
    {
        var list = new JsonArray();
        foreach (var r in plan.Repos)
        {
            var branches = new JsonArray();
            foreach (var b in r.Branches)
            {
                var o = new JsonObject { ["name"] = b.Name, ["where"] = new JsonArray(b.Where.Select(w => (JsonNode?)w).ToArray()), ["class"] = b.Class };
                if (b.Proof is not null) o["proof"] = b.Proof;
                if (b.Commits is not null) o["commits"] = new JsonArray(b.Commits.Select(c => (JsonNode?)new JsonObject { ["sha"] = c.Sha, ["subject"] = c.Subject }).ToArray());
                if (b.TeamSha is not null) o["teamSha"] = b.TeamSha;
                if (b.CloneSha is not null) o["cloneSha"] = b.CloneSha;
                if (b.Member is not null) o["member"] = b.Member;
                branches.Add(o);
            }
            var repo = new JsonObject { ["repo"] = r.Repo, ["baseBranch"] = r.BaseBranch, ["branches"] = branches };
            if (r.Notes.Count > 0) repo["notes"] = new JsonArray(r.Notes.Select(n => (JsonNode?)n).ToArray());
            list.Add(repo);
        }
        return new JsonObject { ["repos"] = list };
    }

    /// <summary>
    /// git.branchRealign {teamId | team, repo, member, expectOld?, expectNew?} -> {oldSha, newSha, ...}: the window asked
    /// the person's yes. Refused with code <c>running</c> while the member runs (or has its interactive session open),
    /// <c>stale</c> when the commits are not the ones shown, and the other refusals' own codes.
    /// </summary>
    private async Task<JsonNode?> BranchRealignAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var memberName = p.OptStr("member") is { Length: > 0 } m ? m : throw new RpcException("bad_params", "member is required");
        var member = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member).FirstOrDefault(x => string.Equals(x.Name, memberName.Trim(), StringComparison.OrdinalIgnoreCase))
                     ?? throw new RpcException("no_such_member", $"{team.Name} has no member '{memberName}'");
        Teams.TeamGitRealign done;
        try
        {
            done = await repos.GitBranchRealignAsync(team.Id, team.Name, p.OptStr("repo"), member.Name, async token =>
                await bus.ActiveRunOfAsync(member.Id, token) is { } run ? $"run {run}"
                : terminals.IsLive(TerminalHub.MemberChannel(member.Id)) ? "its interactive session is open" : null,
                expectOld: p.OptStr("expectOld"), expectNew: p.OptStr("expectNew"), ct: ct);
        }
        catch (Teams.TeamGitRefusal e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException or IOException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        return new JsonObject
        {
            ["oldSha"] = done.OldSha, ["newSha"] = done.NewSha, ["branch"] = done.Branch, ["repo"] = done.Repo, ["member"] = done.Member,
            ["originOldSha"] = done.OriginOldSha, ["originUpdated"] = done.OriginUpdated, ["changed"] = done.Changed, ["message"] = done.Message,
        };
    }

    /// <summary>
    /// git.commitShow {team | teamId, sha, repo?}: a commit of the team's repository, read with plain git: what it
    /// is, where it is, its files. {found: false, goneReason, sha} when git does not have it. codeShown is true here; the
    /// Cloud Link sets it false when members' code is not shown to cloud viewers (and refuses git.commitDiff).
    /// </summary>
    private async Task<JsonNode?> CommitShowAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var sha = p.OptStr("sha") ?? throw new RpcException("bad_params", "sha is required");
        return await CommitCallAsync(async () => (await repos.GitCommitShowAsync(team.Id, team.Name, sha, ct, p.OptStr("repo"))).ToJson());
    }

    /// <summary>
    /// git.commitDiff {team | teamId, sha, path, repo?}: one file's diff in the commit (a merge: against its first
    /// parent), as hunks of lines for side-by-side and inline views; binary or too large: a summary and no hunks.
    /// Errors: gone (git no longer has the commit), no_such_file (the commit does not change that path).
    /// </summary>
    private async Task<JsonNode?> CommitDiffAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var sha = p.OptStr("sha") ?? throw new RpcException("bad_params", "sha is required");
        var path = p.OptStr("path") ?? throw new RpcException("bad_params", "path is required");
        return await CommitCallAsync(async () => (await repos.GitCommitDiffAsync(team.Id, team.Name, sha, path, ct, p.OptStr("repo"))).ToJson());
    }

    /// <summary>
    /// git.commitsResolve {team? | teamId?, ids:[...]}: which of a batch of 7-40 digit hex IDs are commits of the
    /// team's repositories (no team: every team's), {max, results:[{id, valid, matches:[{team, teamId, repo, fullId,
    /// shortId, title, pushed}]}], errors?}. At most <see cref="Teams.TeamRepos.MaxResolveIds"/> distinct IDs. Reads only.
    /// </summary>
    private async Task<JsonNode?> CommitsResolveAsync(RpcArgs p, CancellationToken ct)
    {
        if (p["ids"] is not JsonArray array) throw new RpcException("bad_params", "ids is required: an array of commit IDs");
        var ids = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var s)) throw new RpcException("bad_params", "ids holds strings only");
            ids.Add(s);
        }
        Teams.TeamRepos repos;
        List<(long, string)> teams;
        if (p.OptLong("teamId") is not null || p.OptStr("team") is not null)
        {
            var (r, team) = await TidyTeamAsync(p, ct);
            repos = r;
            teams = [(team.Id, team.Name)];
        }
        else
        {
            repos = bus.Repos ?? throw new RpcException("no_repositories", "this core has no team repositories (no app data folder)");
            teams = [.. (await bus.TeamsAsync(ct)).Select(t => (t.Id, t.Name))];
        }
        return await CommitCallAsync(async () => (await repos.ResolveCommitIdsAsync(teams, ids, ct)).ToJson());
    }

    /// <summary>git.commitRange {team | teamId, repo?, from, to, limit?}: the commits on to that from lacks (the pair a count gives), newest first.</summary>
    private async Task<JsonNode?> CommitRangeAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var from = p.OptStr("from") ?? throw new RpcException("bad_params", "from is required");
        var to = p.OptStr("to") ?? throw new RpcException("bad_params", "to is required");
        var limit = p.OptLong("limit") is { } l ? (int)Math.Clamp(l, 1, Teams.GitPreviews.MaxLimit) : (int?)null;
        return await CommitCallAsync(async () => S(await repos.GitCommitRangeAsync(team.Id, team.Name, from, to, limit, ct, p.OptStr("repo")))!.AsObject());
    }

    /// <summary>git.mergePreview {team | teamId, repo?}: what Merge to main would do, its commits and combined diff; nothing moves.</summary>
    private async Task<JsonNode?> MergePreviewAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        return await CommitCallAsync(async () =>
        {
            var preview = await repos.GitMergePreviewAsync(team.Id, team.Name, ct, p.OptStr("repo"));
            var o = S(preview)!.AsObject();
            o["files"] = new JsonArray([.. preview.Files.Select(f => (JsonNode)f.ToJson())]);
            return o;
        });
    }

    /// <summary>git.mergeDiff {team | teamId, repo?, from, to, path}: one file of a merge preview's combined diff, shaped as git.commitDiff.</summary>
    private async Task<JsonNode?> MergeDiffAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var from = p.OptStr("from") ?? throw new RpcException("bad_params", "from is required");
        var to = p.OptStr("to") ?? throw new RpcException("bad_params", "to is required");
        var path = p.OptStr("path") ?? throw new RpcException("bad_params", "path is required");
        return await CommitCallAsync(async () => (await repos.GitMergeDiffAsync(team.Id, team.Name, from, to, path, ct, p.OptStr("repo"))).ToJson());
    }

    /// <summary>git.deletePreview {team | teamId, repo?, branch}: what deleting the local branch loses.</summary>
    private async Task<JsonNode?> DeletePreviewAsync(RpcArgs p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var branch = p.OptStr("branch") ?? throw new RpcException("bad_params", "branch is required");
        return await CommitCallAsync(async () => S(await repos.GitDeletePreviewAsync(team.Id, team.Name, branch, ct, p.OptStr("repo")))!.AsObject());
    }

    private static async Task<JsonNode?> CommitCallAsync(Func<Task<JsonObject>> read)
    {
        try
        {
            return await read();
        }
        catch (Teams.TeamGitRefusal e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
        catch (Exception e) when (e is Teams.GitException or InvalidOperationException or IOException)
        {
            throw new RpcException("git_failed", e.Message);
        }
    }

    /// <summary>Tells the Manager to bring the team branch current with the base (Yawble ask-team), as a new deliverable.</summary>
    private async Task<JsonNode?> AskTeamAsync(long teamId, CancellationToken ct, string? repo = null)
    {
        var (repos, team) = await GitTeamAsync(teamId, ct);
        string text;
        try
        {
            text = await repos.GitAskTeamTextAsync(team.Id, team.Name, ct, repo);
        }
        catch (Exception e) when (e is Teams.GitException or InvalidOperationException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        return await TellManagerAsync(teamId, text, ct);
    }

    /// <summary>git.webLink: the web address of a commit, branch, file, compare or pull request, or { url: null }.</summary>
    private async Task<JsonNode?> WebLinkAsync(RpcArgs p, CancellationToken ct)
    {
        // team: the team's id or its name (teamId also taken).
        long? id = p.OptLong("teamId") ?? p.OptLong("team");
        if (id is null && p.OptStr("team") is { } t && long.TryParse(t, out var parsed)) id = parsed;
        var (repos, team) = id is { } teamId ? await GitTeamAsync(teamId, ct) : await TidyTeamAsync(p, ct);
        var kind = p.OptStr("kind")?.Trim().ToLowerInvariant() switch
        {
            "commit" => Teams.WebLinkKind.Commit,
            "branch" => Teams.WebLinkKind.Branch,
            "file" => Teams.WebLinkKind.File,
            "compare" => Teams.WebLinkKind.Compare,
            "pr" => Teams.WebLinkKind.Pr,
            var k => throw new RpcException("bad_params", $"kind must be commit, branch, file, compare or pr (not '{k}')"),
        };
        var req = new Teams.WebLinkRequest(kind, p.OptStr("commit")?.Trim(), p.OptStr("branch")?.Trim(), p.OptStr("file")?.Trim(),
            p.OptStr("from")?.Trim(), p.OptStr("to")?.Trim(), p.OptLong("pr") ?? (long.TryParse(p.OptStr("pr"), out var n) ? n : null));
        try
        {
            return new JsonObject { ["url"] = await repos.GitWebLinkAsync(team.Id, p.OptStr("repo"), req, ct) };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Exception e) when (e is Teams.GitException or IOException) { throw new RpcException("git_failed", e.Message); }
    }
}
