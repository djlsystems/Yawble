using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// A team's repositories (Team settings > Repositories): the main one and the extras, adding and removing an extra, a
/// repository's provider and link pattern, and the team's push and sync settings.
/// </summary>
internal sealed class RepoRoutes(BusEngine engine) : BusRoutes(engine)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.ReadOrSet("teams.syncToBase", "on", async (p, ct) => await SyncSettingAsync(p.Long("teamId"), p.OptBool("on"), ct));
        routes.ReadOrSet("teams.push", "on", (p, ct) => PushSetting(p.Long("teamId"), p.OptBool("on")));
        routes.Read("teams.repos", async (p, ct) => await TeamReposListAsync(p.Long("teamId"), ct));
        routes.Change("teams.addRepo", async (p, ct) => await AddRepoAsync(p.Long("teamId"), p, ct));
        routes.Change("teams.removeRepo", async (p, ct) => await RemoveRepoAsync(p.Long("teamId"), p.Str("name"), ct));
        // A repository's provider override and link pattern (Team settings > Repositories).
        routes.Change("teams.setRepo", async (p, ct) => await SetRepoAsync(p.Long("teamId"), p, ct));
        // Whether the app opens pull requests for a repository after a finished deliverable (auto) or never.
        routes.Change("teams.setRepoPullRequests", async (p, ct) => await SetRepoPullRequestsAsync(p.Long("teamId"), p, ct));
        // A repository that has no address gets one (an imported or moved team keeps them; an older one did not).
        routes.Change("teams.setRepoOrigin", async (p, ct) => await SetRepoOriginAsync(p.Long("teamId"), p, ct));
        // Make main: what it would change (read-only), and the switch itself.
        routes.Read("teams.makeMainPreview", async (p, ct) => await MakeMainPreviewAsync(p.Long("teamId"), p.Str("name"), ct));
        routes.Change("teams.makeMain", async (p, ct) => await MakeMainAsync(p.Long("teamId"), p.Str("name"), ct));
    }

    /// <summary>teams.makeMainPreview { teamId, name (an added writable repository) } -> { lines: [string] }: what Make main would change.</summary>
    private async Task<JsonNode?> MakeMainPreviewAsync(long teamId, string name, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var team = await TeamNameOf(teamId, ct);
        try
        {
            var lines = await repos.MakeMainPreviewAsync(teamId, team, name, ct);
            return new JsonObject { ["lines"] = new JsonArray([.. lines.Select(l => (JsonNode?)JsonValue.Create(l))]) };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Teams.GitException e) { throw new RpcException("git_failed", e.Message); }
    }

    /// <summary>
    /// teams.makeMain { teamId, name } -> { main, path, oldName (null: the old main was removed), oldPath, oldRemoved, left: [string] }.
    /// Refused with code <c>running</c> (names the running members) and <c>unmerged</c> (names each member and branch whose
    /// clone has commits the team's repository does not).
    /// </summary>
    private async Task<JsonNode?> MakeMainAsync(long teamId, string name, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var team = await TeamNameOf(teamId, ct);
        try
        {
            var done = await repos.MakeMainAsync(teamId, team, name, async token => (await bus.TeamQuietAsync(team, token)).Working, ct);
            return new JsonObject
            {
                ["main"] = done.Name, ["path"] = done.Path, ["oldName"] = done.OldName, ["oldPath"] = done.OldPath, ["oldRemoved"] = done.OldRemoved,
                ["left"] = new JsonArray([.. done.Left.Select(l => (JsonNode?)JsonValue.Create(l))]),
            };
        }
        catch (Teams.TeamGitRefusal e) { throw new RpcException(e.Code, e.Message); }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Teams.GitException e) { throw new RpcException("git_failed", e.Message); }
    }

    /// <summary>Reads, or sets, whether the team's branches are pushed to its repository's origin after runs.</summary>
    private JsonNode PushSetting(long teamId, bool? on)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        if (on is { } v) repos.SetPushesToOrigin(teamId, v);
        return new JsonObject { ["on"] = repos.PushesToOrigin(teamId), ["origin"] = repos.RepoOf(teamId)?.Path };
    }

    /// <summary>
    /// Reads, or sets, "Bring branches up to the base before new work" (on by default), with what the team page shows:
    /// the note of a sync that could not be done (with its files), the member conflicts the team is handling (each read
    /// looks at git again and drops a member's as soon as its branch has the parked work) and how far the team branch is
    /// behind its base (read-only git in the team repository: no fetch).
    /// </summary>
    private async Task<JsonNode> SyncSettingAsync(long teamId, bool? on, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        if (on is { } v) repos.SetSyncsToBase(teamId, v);
        Teams.TeamBehind? behind = null;
        if ((await bus.TeamsForScreenAsync(ct)).FirstOrDefault(t => t.Id == teamId) is { } team)
        {
            try { behind = await repos.BehindBaseAsync(teamId, team.Name, DateTimeOffset.UtcNow, ct); }
            catch (Exception e) when (e is Teams.GitException or IOException or InvalidOperationException) { }
        }
        // A git read that fails still answers what is stored, with git's message in error.
        var state = await repos.SyncStateAsync(teamId, ct);
        return new JsonObject
        {
            // note: only what the person must act on (the team branch's conflict, a fetch-back that failed, an escalated
            // member conflict), null when nothing. members: every member conflict the team is handling, escalated or not.
            ["on"] = repos.SyncsToBase(teamId), ["note"] = state.Note,
            ["members"] = new JsonArray([.. state.Members.Select(m => (JsonNode)new JsonObject
            {
                ["member"] = m.Member, ["branch"] = m.Branch, ["repo"] = m.Repo,
                ["files"] = new JsonArray([.. m.Files.Select(f => (JsonNode)JsonValue.Create(f)!)]),
                ["since"] = m.Since.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["escalated"] = m.Escalated, ["reason"] = m.Reason, ["line"] = m.Line,
            })]),
            ["staleAfterMinutes"] = (int)Teams.TeamRepos.StaleAfter.TotalMinutes,
            ["baseBranch"] = repos.RepoOf(teamId)?.BaseBranch,
            ["behind"] = behind is { Behind: > 0 } b ? new JsonObject { ["teamBranch"] = b.TeamBranch, ["count"] = b.Behind, ["text"] = b.Text, ["from"] = b.Range?.From, ["to"] = b.Range?.To } : null,
            // error: why git could not be read for this answer (note and members are then what is stored), null when it could.
            ["error"] = state.Error,
        };
    }

    /// <summary>The team's repositories: its main one (the run's cwd) and the others by name (0022).</summary>
    private async Task<JsonNode> TeamReposListAsync(long teamId, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var extras = new JsonArray();
        foreach (var e in repos.ExtrasOf(teamId)) extras.Add(await ExtraRepoJsonAsync(repos, teamId, e, ct));
        return new JsonObject { ["main"] = await MainRepoJsonAsync(repos, teamId, ct), ["extras"] = extras };
    }

    /// <summary>teams.repos' main entry, or null before the team's repository is made. Its origin (redacted) shows which repository it is.</summary>
    private async Task<JsonObject?> MainRepoJsonAsync(Teams.TeamRepos repos, long teamId, CancellationToken ct)
    {
        if (repos.RepoOf(teamId) is not { } main) return null;
        var host = await repos.HostViewAsync(teamId, Teams.TeamRepos.MainRepoName, ct);
        var origin = host.Origin is null ? null : Teams.PersonGitPush.Redact(host.Origin);
        var o = new JsonObject
        {
            ["path"] = main.Path, ["baseBranch"] = main.BaseBranch, ["managed"] = main.Managed, ["origin"] = origin, ["suggestedOrigin"] = null,
            ["name"] = origin is null ? null : Teams.TeamRepos.SuggestRepoName(origin),
        };
        AddHost(o, host);
        o["pullRequests"] = PullRequestMode(repos, teamId, Teams.TeamRepos.MainRepoName);
        // hidden: the main repository is the unused app-made one while the team works in an added repository; the Git
        // dialog opens on the added one and shows this one only when asked.
        o["hidden"] = (await bus.TeamsForScreenAsync(ct)).FirstOrDefault(t => t.Id == teamId) is { } team && await repos.MainIsUnusedAppMadeAsync(teamId, team.Name, ct);
        return o;
    }

    /// <summary>One entry of teams.repos' extras.</summary>
    private static async Task<JsonObject> ExtraRepoJsonAsync(Teams.TeamRepos repos, long teamId, Teams.ExtraRepo e, CancellationToken ct)
    {
        var o = new JsonObject { ["name"] = e.Name, ["path"] = e.Path, ["writable"] = e.Writable, ["baseBranch"] = e.BaseBranch, ["source"] = e.Source };
        var host = await repos.HostViewAsync(teamId, e.Name, ct);
        var origin = host.Origin is null ? null : Teams.PersonGitPush.Redact(host.Origin);
        o["origin"] = origin;
        o["suggestedOrigin"] = origin is null ? Teams.TeamRepos.SuggestedOrigin(e.Source) : null;
        AddHost(o, host);
        o["pullRequests"] = PullRequestMode(repos, teamId, e.Name);
        return o;
    }

    /// <summary>A repository's pull request setting as teams.repos shows it: "auto" (the default) or "never".</summary>
    private static string PullRequestMode(Teams.TeamRepos repos, long teamId, string repo) =>
        repos.NoPullRequests(teamId, repo) ? Teams.RepoPullRequests.Never : Teams.RepoPullRequests.Auto;

    /// <summary>
    /// A repository's provider fields: provider = the person's OVERRIDE (null: detected),
    /// providerDetected = what the origin says, linkPattern, prSupported and prUnavailable (why not, or null).
    /// </summary>
    private static void AddHost(JsonObject o, Teams.RepoHostView h)
    {
        o["provider"] = h.Override is { } k ? Teams.RepoProviders.WireName(k) : null;
        o["providerDetected"] = Teams.RepoProviders.WireName(h.Detected);
        o["linkPattern"] = h.LinkPattern;
        o["prSupported"] = h.PrSupported;
        o["prUnavailable"] = h.PrUnavailable;
    }

    /// <summary>
    /// teams.setRepo { teamId, name (an extra's name; absent, null or "main": the main repository), provider (github,
    /// gitlab, bitbucket, azuredevops, gitea, none; null, "" or "auto": no override, detect), linkPattern (null or "":
    /// none) } -> the repository's entry as in teams.repos, or {} when the main repository is not made yet.
    /// </summary>
    private async Task<JsonNode?> SetRepoAsync(long teamId, RpcArgs p, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        await TeamNameOf(teamId, ct);
        var wire = p.OptStr("provider");
        Teams.RepoProviderKind? provider = null;
        if (!string.IsNullOrWhiteSpace(wire) && !string.Equals(wire.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            provider = Teams.RepoProviders.FromWire(wire) ?? throw new RpcException("invalid", $"unknown provider '{wire}': use github, gitlab, bitbucket, azuredevops, gitea or none");
        var name = p.OptStr("name");
        try { repos.SetHostSetting(teamId, name, provider, p.OptStr("linkPattern")); }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        if (!string.IsNullOrWhiteSpace(name) && repos.ExtrasOf(teamId).FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } extra)
            return await ExtraRepoJsonAsync(repos, teamId, extra, ct);
        return await MainRepoJsonAsync(repos, teamId, ct) ?? new JsonObject();
    }

    /// <summary>
    /// teams.setRepoPullRequests { teamId, name (an extra's name; absent, null or "main": the main repository),
    /// pullRequests ("auto": the app opens them; "never": the team merges into the base directly) } -> the repository's
    /// entry as in teams.repos, or {} when the main repository is not made yet.
    /// </summary>
    private async Task<JsonNode?> SetRepoPullRequestsAsync(long teamId, RpcArgs p, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        await TeamNameOf(teamId, ct);
        var name = p.OptStr("name");
        try { repos.SetPullRequestMode(teamId, name, p.OptStr("pullRequests") ?? ""); }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        if (!string.IsNullOrWhiteSpace(name) && repos.ExtrasOf(teamId).FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } extra)
            return await ExtraRepoJsonAsync(repos, teamId, extra, ct);
        return await MainRepoJsonAsync(repos, teamId, ct) ?? new JsonObject();
    }

    /// <summary>
    /// teams.setRepoOrigin { teamId, name (an extra's name; absent, null or "main": the main repository), url } ->
    /// { repo: the repository's entry as in teams.repos, reached: bool, reason: string|null }. Refused with <c>invalid</c> (not an
    /// address, one with a user name, password or token, or no such repository), <c>has_origin</c> (it has one; never replaced)
    /// and <c>git_failed</c>; no refusal holds the address. The address is set under the team's lock; then git asks it once
    /// (<c>ls-remote</c>, no prompt, at most 20 seconds): no answer still answers with the address set, reached false and the reason.
    /// </summary>
    private async Task<JsonNode?> SetRepoOriginAsync(long teamId, RpcArgs p, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        await TeamNameOf(teamId, ct);
        var name = p.OptStr("name");
        Teams.RepoOriginSet set;
        try { set = await repos.SetOriginAsync(teamId, name, p.OptStr("url") ?? "", ct); }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Teams.TeamGitRefusal e) { throw new RpcException(e.Code, e.Message); }
        catch (Teams.GitException e) { throw new RpcException("git_failed", e.Message); }

        // The lock is released: the question may take as long as the network does.
        var reached = false;
        string? reason = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Teams.RepoOriginAsk.Limit);
            var r = await Teams.NewTeamRepos.ReachAsync(set.Url, null, cts.Token);
            reached = r.Ok;
            reason = r.Ok ? null : r.Reason;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { reason = "the address did not answer in time"; }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { reason = "the address could not be asked"; }

        var entry = repos.ExtrasOf(teamId).FirstOrDefault(e => string.Equals(e.Name, set.Name, StringComparison.OrdinalIgnoreCase)) is { } extra
            ? await ExtraRepoJsonAsync(repos, teamId, extra, ct)
            : await MainRepoJsonAsync(repos, teamId, ct) ?? new JsonObject();
        return new JsonObject { ["repo"] = entry, ["reached"] = reached, ["reason"] = reason };
    }

    private async Task<JsonNode?> AddRepoAsync(    private async Task<JsonNode?> AddRepoAsync(long teamId, RpcArgs p, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var team = await TeamNameOf(teamId, ct);
        var writable = p.OptBool("writable") ?? true; // writable unless said otherwise
        try
        {
            var added = await repos.AddExtraAsync(teamId, team, p.OptStr("name"), p.OptStr("path"), p.OptStr("url"), writable, ct);
            return new JsonObject { ["name"] = added.Name, ["path"] = added.Path, ["writable"] = added.Writable, ["baseBranch"] = added.BaseBranch };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Teams.GitException e) { throw new RpcException("git_failed", e.Message); }
    }

    private async Task<JsonNode?> RemoveRepoAsync(long teamId, string name, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var team = await TeamNameOf(teamId, ct);
        var quiet = await bus.TeamQuietAsync(team, ct);
        if (quiet.Working.Count > 0)
            throw new RpcException("not_quiet", $"{string.Join(", ", quiet.Working)} {(quiet.Working.Count == 1 ? "is" : "are")} working; remove the repository when they have finished");
        var members = (await bus.AllMemberRowsAsync(ct)).Where(m => m.TeamId == teamId).Select(m => m.Name).ToList();
        try
        {
            var left = repos.RemoveExtra(teamId, team, members, name);
            return new JsonObject { ["left"] = new JsonArray([.. left.Select(l => (JsonNode?)JsonValue.Create(l))]) };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
    }
}
