using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// A repository's "Pull requests" setting: <see cref="Auto"/> (the default: the app opens one after a finished
/// deliverable) or <see cref="Never"/> (the team merges into the base branch directly; the app opens none and records
/// where the work landed instead). The main repository's setting is the team's.
/// </summary>
public static class RepoPullRequests
{
    public const string Auto = "auto";
    public const string Never = "never";

    /// <summary>How agents' texts name a repository: "the main repository" for the main one ("main" or none), else the extra's name.</summary>
    public static string Label(string? repo) =>
        string.IsNullOrWhiteSpace(repo) || string.Equals(repo.Trim(), TeamRepos.MainRepoName, StringComparison.OrdinalIgnoreCase) ? "the main repository" : repo.Trim();

    /// <summary>The Manager's prompt line for a writable repository set to never (one on auto has none).</summary>
    public static string ManagerLine(string teamBranch, string baseBranch, string label) =>
        $"This team merges {teamBranch} into {baseBranch} directly and pushes {baseBranch} itself for {label}: the app opens no pull request there and pr_open is refused, " +
        $"so never open one. Finish only when origin/{baseBranch} contains the work; the Concierge's Update reports where it landed.";

    /// <summary>
    /// What deliverable_complete's answer adds, for the team's writable repositories by setting: <paramref name="autoText"/>
    /// (today's words) when none is set to never.
    /// </summary>
    public static string DeclaredNext(string autoText, IReadOnlyList<string> auto, IReadOnlyList<string> never) =>
        never.Count == 0 ? autoText
        : auto.Count == 0 ? ". After this run ends the app pushes the team branch; it opens no pull request (this team is set to Pull requests: never), " +
                            "and the Concierge's Update reports where the work landed. End your turn."
        : $". After this run ends the app pushes the team branch and tries to open its pull request into the base for {Names(auto)} (on auto); " +
          $"it opens none for {Names(never)} (set to Pull requests: never). The Concierge's Update reports each pull request's address or why none was opened, " +
          "and where the work landed for the rest. End your turn.";

    /// <summary>The idle reminder's words in its deliverable_complete bullet, by the same split.</summary>
    public static string ReminderNote(IReadOnlyList<string> auto, IReadOnlyList<string> never) =>
        never.Count == 0 ? "(the branch and its commit; after the push the app tries to open its pull request, so promise none)"
        : auto.Count == 0 ? "(the branch and its commit; the app opens no pull request for this team, so say where the work landed: origin/<base> or only the team branch)"
        : $"(the branch and its commit; after the push the app tries to open the pull request for {Names(auto)} (on auto), so promise none, and opens none for " +
          $"{Names(never)} (set to never), so say where that work landed: origin/<base> or only the team branch)";

    private static string Names(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
}

public sealed partial class TeamRepos
{
    /// <summary>
    /// Whether a repository ("main" or none: the main one; else an extra's name, any case) is set to
    /// <see cref="RepoPullRequests.Never"/>. False for a repository with no setting, or one the team does not have.
    /// </summary>
    public bool NoPullRequests(long teamId, string? repo)
    {
        using var c = Open();
        return c.Scalar("SELECT mode FROM team_repo_pull_requests WHERE team_id = $t AND repo = $r COLLATE NOCASE;",
            ("$t", teamId), ("$r", HostKey(repo))) is string mode && mode == RepoPullRequests.Never;
    }

    /// <summary>The same by team name (the Concierge's tools know the team by name); false for an unknown team.</summary>
    public bool NoPullRequests(string teamName, string? repo)
    {
        using var c = Open();
        return c.Scalar("SELECT id FROM teams WHERE name = $n COLLATE NOCASE;", ("$n", teamName)) is long id && NoPullRequests(id, repo);
    }

    /// <summary>
    /// The team's writable repositories (the main one, then its writable extras) split by setting, each by its label
    /// (<see cref="RepoPullRequests.Label"/>). Read-only references never get a pull request and are in neither list.
    /// </summary>
    public (IReadOnlyList<string> Auto, IReadOnlyList<string> Never) PullRequestModesOf(long teamId)
    {
        var auto = new List<string>();
        var never = new List<string>();
        foreach (var name in ExtrasOf(teamId).Where(e => e.Writable).Select(e => e.Name).Prepend(MainRepoName))
            (NoPullRequests(teamId, name) ? never : auto).Add(RepoPullRequests.Label(name));
        return (auto, never);
    }

    /// <summary>
    /// Sets a repository's pull request mode: <see cref="RepoPullRequests.Auto"/> (clears the setting) or
    /// <see cref="RepoPullRequests.Never"/>. Any other mode, or a repository the team does not have, is refused
    /// (<see cref="ArgumentException"/>).
    /// </summary>
    public void SetPullRequestMode(long teamId, string? repo, string mode)
    {
        var key = HostKey(repo);
        if (!string.Equals(key, MainRepoName, StringComparison.OrdinalIgnoreCase) && !ExtrasOf(teamId).Any(e => string.Equals(e.Name, key, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"the team has no repository named {key}");
        var m = mode?.Trim().ToLowerInvariant();
        if (m is not (RepoPullRequests.Auto or RepoPullRequests.Never))
            throw new ArgumentException($"unknown pull request setting '{mode}': use {RepoPullRequests.Auto} or {RepoPullRequests.Never}");
        if (m == RepoPullRequests.Auto)
            Exec("DELETE FROM team_repo_pull_requests WHERE team_id = $t AND repo = $r COLLATE NOCASE;", ("$t", teamId), ("$r", key));
        else
            Exec("DELETE FROM team_repo_pull_requests WHERE team_id = $t AND repo = $r COLLATE NOCASE; " +
                 "INSERT INTO team_repo_pull_requests (team_id, repo, mode, updated_at) VALUES ($t, $r, $m, $u);",
                ("$t", teamId), ("$r", key), ("$m", m), ("$u", DateTimeOffset.UtcNow.ToString("O")));
    }

    /// <summary>
    /// For a repository set to never: where the team branch's work landed, after fetching origin's base branch (the
    /// run's publish pushes but never fetches it, and the team may have pushed its base itself). A failed fetch is
    /// logged and the last-fetched origin base is used. Never calls a pull request provider.
    /// </summary>
    private async Task<string> WhereWorkLandedAsync(long teamId, string name, string path, string head, string baseBranch, CancellationToken ct)
    {
        if (await RevAsync(path, "refs/heads/" + head, ct) is not { } tip)
            return $"{name} has no branch {head}, so there is nothing to report";
        if (await OriginUrlAsync(path, ct) is not null)
        {
            var gate = _teamLocks.GetOrAdd(teamId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                var fetched = FetchOriginSeam is { } seam
                    ? await seam(path, ct)
                    : await Pusher.RunAsync(path, ["fetch", "-q", "--no-tags", "origin", $"+refs/heads/{baseBranch}:refs/remotes/origin/{baseBranch}"], ct);
                if (fetched.ExitCode != 0)
                    _log?.Invoke($"{name}: could not fetch origin's {baseBranch} before saying where {head} landed: {PersonGitPush.Redact(string.Join('\n', fetched.Stderr, fetched.Stdout).Trim())}");
            }
            finally { gate.Release(); }
        }
        if (await RevAsync(path, "refs/remotes/origin/" + baseBranch, ct) is { } originBase && await AddsNothingToAsync(path, tip, originBase, ct))
            return $"merged into {baseBranch} at {Short7(originBase)}, origin/{baseBranch} has it";
        if (await RevAsync(path, "refs/heads/" + baseBranch, ct) is { } localBase && await AddsNothingToAsync(path, tip, localBase, ct))
            return $"merged into {baseBranch} at {Short7(localBase)}, but origin/{baseBranch} does not have it (not pushed)";
        return $"only on {head}, {baseBranch} not updated";
    }

    private static string Short7(string sha) => sha[..Math.Min(7, sha.Length)];
}
