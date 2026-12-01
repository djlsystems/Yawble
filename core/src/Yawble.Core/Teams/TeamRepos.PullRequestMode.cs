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
