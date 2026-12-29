using System.Globalization;
using System.Text.RegularExpressions;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// The pull request of a finished deliverable's team branch in one team repository, as the app left it after the run
/// that declared the deliverable complete: <see cref="Opened"/> (the app opened it), <see cref="Existing"/> (one was
/// already open for that head) or <see cref="None"/> with <see cref="Reason"/> (no origin, no pull requests for that
/// host, the branch not on origin or adding nothing to the base, or the CLI's refusal), or <see cref="Direct"/> for a
/// repository set to never (<see cref="RepoPullRequests.Never"/>) with <see cref="Reason"/> saying where the work landed.
/// </summary>
/// <param name="Repo">"main" (the team's main repository) or the name of one of its other writable repositories.</param>
/// <param name="Url">The pull request's web address, or what the CLI answered when it gave none; null for <see cref="None"/>.</param>
/// <param name="Push">What became of the team branch's push to this repository's origin, as the app found it right after
/// the run's publish: <see cref="Pushed"/>, <see cref="NoOrigin"/>, <see cref="PushOff"/>, <see cref="PushFailed"/> or
/// <see cref="NotPushed"/>. Carried in the run end's payload (run.pullRequests), not stored: null for a row read back
/// (<see cref="TeamRepos.PullRequestsOf"/>) or when it could not be read.</param>
public sealed record DeliverablePullRequest(long Deliverable, string Repo, string Head, string Base, string State, string? Url, string? Reason, DateTimeOffset At,
    string? Push = null)
{
    public const string Opened = "opened";
    public const string Existing = "existing";
    public const string None = "none";
    public const string Direct = "direct";

    /// <summary>Origin has the team branch at the team's tip.</summary>
    public const string Pushed = "pushed";

    /// <summary>The repository has no origin: nothing is pushed.</summary>
    public const string NoOrigin = "noOrigin";

    /// <summary>The person turned pushing to origin off for this team.</summary>
    public const string PushOff = "off";

    /// <summary>The run's publish failed or was refused, and origin does not have the team's tip.</summary>
    public const string PushFailed = "failed";

    /// <summary>Origin does not have the team's tip, and the publish did not fail (nothing of the team's to push).</summary>
    public const string NotPushed = "notPushed";
}

public sealed partial class TeamRepos
{
    /// <summary>
    /// The pull requests of a provider (GitHub, GitLab, Azure DevOps), or null when it has none here. By default the
    /// person's CLI on the host, from its file in <see cref="CliFiles"/>; tests pass a fake.
    /// </summary>
    public Func<RepoProviderKind, IPullRequestProvider?> PullRequestsFor
    {
        get => _pullRequestsFor ?? (kind => PullRequestProviders.For(kind, PullRequestProviders.HostRunner(CliFiles)));
        init => _pullRequestsFor = value;
    }

    private readonly Func<RepoProviderKind, IPullRequestProvider?>? _pullRequestsFor;

    /// <summary>What became of a deliverable's pull requests, one per team repository (main first); empty before its declaring run ended.</summary>
    public IReadOnlyList<DeliverablePullRequest> PullRequestsOf(long deliverable)
    {
        using var c = Open();
        using var cmd = c.Command(
            "SELECT deliverable, repo, head, base, state, url, reason, at FROM deliverable_pull_requests WHERE deliverable = $d " +
            "ORDER BY CASE WHEN repo = $main THEN 0 ELSE 1 END, repo;", ("$d", deliverable), ("$main", MainRepoName));
        using var r = cmd.ExecuteReader();
        var list = new List<DeliverablePullRequest>();
        while (r.Read())
            list.Add(new DeliverablePullRequest(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.StringOrNull(5), r.StringOrNull(6),
                DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return list;
    }

    /// <summary>
    /// After the run that declared <paramref name="deliverable"/> complete was published: in each of the team's writable
    /// repositories, a pull request from the team branch into the repository's base branch. One already open for that
    /// head is reused (its address recorded); otherwise one is opened with <paramref name="title"/> and
    /// <paramref name="body"/>. The team branch must be on origin (as of the push) and add something to origin's base.
    /// Never merges. Never throws for git or the CLI: every outcome, a refusal included, is recorded
    /// (<see cref="PullRequestsOf"/>) and returned.
    /// </summary>
    /// <param name="push">The run's publish, so a branch that did not reach origin says why.</param>
    public async Task<IReadOnlyList<DeliverablePullRequest>> OpenPullRequestsAsync(MemberRef member, long deliverable, string title, string body,
        TeamPublishReport? push, CancellationToken ct)
    {
        var repos = new List<(string Name, string Path, string BaseBranch)>();
        if (RepoOf(member.TeamId) is { } main && Directory.Exists(main.Path)) repos.Add((MainRepoName, main.Path, main.BaseBranch));
        foreach (var extra in ExtrasOf(member.TeamId).Where(e => e.Writable && Directory.Exists(e.Path))) repos.Add((extra.Name, extra.Path, extra.BaseBranch));
        var head = TeamBranchFor(member.Team);
        var results = new List<DeliverablePullRequest>();
        foreach (var (name, path, baseBranch) in repos)
        {
            var (state, url, reason) = NoPullRequests(member.TeamId, name)
                ? await DirectOfRepoAsync(member.TeamId, name, path, head, baseBranch, ct)
                : await PullRequestOfRepoAsync(member.TeamId, name, path, head, baseBranch, title, body, push, ct);
            var row = new DeliverablePullRequest(deliverable, name, head, baseBranch, state, url, reason, _clock.GetUtcNow(),
                await PushOfRepoAsync(member.TeamId, path, head, push, ct));
            Exec("INSERT OR REPLACE INTO deliverable_pull_requests (deliverable, team_id, repo, head, base, state, url, reason, at) " +
                 "VALUES ($d, $t, $r, $h, $b, $s, $u, $why, $at);",
                ("$d", deliverable), ("$t", member.TeamId), ("$r", name), ("$h", head), ("$b", baseBranch), ("$s", state), ("$u", url), ("$why", reason),
                ("$at", row.At.ToString("O", CultureInfo.InvariantCulture)));
            results.Add(row);
            _log?.Invoke($"team {member.Team}: deliverable {deliverable}: {name}: pull request {state}{(url is null ? "" : " " + url)}{(reason is null ? "" : ": " + reason)}");
        }
        return results;
    }

    /// <summary>
    /// What became of the team branch's push to this repository's origin, read from git right after the run's publish:
    /// no origin, pushing off, origin at the team's tip (pushed), or not there (the publish failed or was refused, or it
    /// had nothing to push). Null when git could not be read. Never guessed from a reason's words.
    /// </summary>
    private async Task<string?> PushOfRepoAsync(long teamId, string path, string head, TeamPublishReport? push, CancellationToken ct)
    {
        try
        {
            if (await OriginOfAsync(path, ct) is null) return DeliverablePullRequest.NoOrigin;
            if (!PushesToOrigin(teamId)) return DeliverablePullRequest.PushOff;
            if (await RevAsync(path, "refs/heads/" + head, ct) is { } tip && await RevAsync(path, "refs/remotes/origin/" + head, ct) == tip)
                return DeliverablePullRequest.Pushed;
            return push is { Result: TeamPublishResult.PushFailed or TeamPublishResult.Rejected } ? DeliverablePullRequest.PushFailed : DeliverablePullRequest.NotPushed;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>A repository set to never: no provider is asked; the row says where the work landed. Never throws for git.</summary>
    private async Task<(string State, string? Url, string? Reason)> DirectOfRepoAsync(long teamId, string name, string path, string head, string baseBranch,
        CancellationToken ct)
    {
        try
        {
            return (DeliverablePullRequest.Direct, null, await WhereWorkLandedAsync(teamId, name, path, head, baseBranch, ct));
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (DeliverablePullRequest.Direct, null, $"where the work landed could not be read: {PersonGitPush.Redact(ex.Message)}");
        }
    }

    private async Task<(string State, string? Url, string? Reason)> PullRequestOfRepoAsync(long teamId, string name, string path, string head, string baseBranch,
        string title, string body, TeamPublishReport? push, CancellationToken ct)
    {
        try
        {
            var origin = await OriginOfAsync(path, ct);
            var setting = HostSettingOf(teamId, name);
            var kind = setting?.Provider ?? RepoProviders.Detect(origin);
            if (RepoHost.PullRequestsUnavailable(name, origin, kind) is { } unavailable) return (DeliverablePullRequest.None, null, unavailable);
            if (await RevAsync(path, "refs/heads/" + head, ct) is null)
                return (DeliverablePullRequest.None, null, $"{name} has no branch {head}, so there is nothing to open a pull request for");
            if (await RevAsync(path, "refs/remotes/origin/" + head, ct) is not { } onOrigin)
            {
                var why = push is { Result: TeamPublishResult.PushFailed or TeamPublishResult.Rejected, Reason: { } r } ? $" (the push did not go: {r})" : "";
                return (DeliverablePullRequest.None, null, $"{head} is not on {name}'s origin{why}, so no pull request was opened");
            }
            if (await RevAsync(path, "refs/remotes/origin/" + baseBranch, ct) is { } originBase && await AddsNothingToAsync(path, onOrigin, originBase, ct))
                return (DeliverablePullRequest.None, null, $"{head} adds nothing to {baseBranch} on {name}'s origin, so no pull request was opened");
            if (PullRequestsFor(kind) is not { } prs)
                return (DeliverablePullRequest.None, null, $"pull requests for {RepoProviders.Label(kind)} cannot be opened from here");
            // One already open for the head is the deliverable's: its address is kept, no second one is opened.
            if (await prs.OpenListAsync(path, ct) is { } open && open.TryGetValue(head, out var existing))
                return (DeliverablePullRequest.Existing, AddressOf(origin, setting, existing), null);
            try
            {
                var answer = await prs.OpenAsync(path, head, baseBranch, title, body, ct);
                return (DeliverablePullRequest.Opened, AddressOf(origin, setting, answer), null);
            }
            catch (ArgumentException ex)
            {
                return (DeliverablePullRequest.None, null, $"the pull request could not be opened: {ex.Message}");
            }
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (DeliverablePullRequest.None, null, $"the pull request could not be opened: {PersonGitPush.Redact(ex.Message)}");
        }
    }

    /// <summary>
    /// A pull request's web address from what the CLI said: the first web address in it, else its number ("#7 Title",
    /// "pull request 7", "!7") made into the provider's link; else the CLI's answer as it was.
    /// </summary>
    internal static string? AddressOf(string? origin, RepoHostSetting? setting, string answer)
    {
        if (WebAddress().Match(answer) is { Success: true } m) return m.Value.TrimEnd('.', ',', ')');
        if (PrNumber().Match(answer) is { Success: true } n && long.TryParse(n.Groups[1].Value, CultureInfo.InvariantCulture, out var number)
            && RepoProviders.Link(origin, setting, new WebLinkRequest(WebLinkKind.Pr, Pr: number)) is { } link)
            return link;
        var text = answer.Trim();
        return text.Length == 0 ? null : text;
    }

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex WebAddress();

    [GeneratedRegex(@"(?:#|!|pull request )(\d+)")]
    private static partial Regex PrNumber();
}
