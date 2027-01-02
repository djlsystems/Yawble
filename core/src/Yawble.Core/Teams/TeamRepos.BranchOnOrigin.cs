using System.ComponentModel;
using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>
/// Which commit a branch is at on origin right now, for each of a team's repositories (the main one and every extra one,
/// read-only ones too). Asked with <c>ls-remote</c> through the person's own git and sign-in: no prompt, a time limit,
/// nothing fetched and no ref changed.
/// </summary>
public sealed partial class TeamRepos
{
    /// <summary>How long one repository's origin may take to answer.</summary>
    internal TimeSpan BranchAskLimit { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Tests only: stands in for <c>ls-remote</c> against origin (git's local transport cannot run in a sandbox), with the
    /// repository's folder and git's arguments.
    /// </summary>
    internal Func<string, IReadOnlyList<string>, CancellationToken, Task<GitResult>>? BranchAskSeam { get; set; }

    /// <summary>Whether <paramref name="branch"/> may be asked about: a branch name git accepts that cannot be read as an option.</summary>
    public static bool IsAskableBranch(string branch) =>
        !branch.StartsWith('-') && !branch.Any(char.IsControl) && Concierge.CloneHead.IsBranchName(branch);

    /// <summary>
    /// One line per repository of the team, the main one first: <c>name: branch is at &lt;full sha&gt; on origin</c>, or that
    /// there is no such branch, no origin, or no answer (with why). The repositories are asked side by side.
    /// </summary>
    public async Task<IReadOnlyList<string>> BranchOnOriginAsync(long teamId, string team, string branch, CancellationToken ct = default)
    {
        if (!IsAskableBranch(branch)) throw new ArgumentException($"'{branch}' is not a branch name");
        var main = await EnsureTeamRepoAsync(teamId, team, ct);
        var repositories = new List<(string Name, string Path)> { ("main repository", main.Path) };
        repositories.AddRange(ExtrasOf(teamId).Select(e => (e.Name, e.Path)));
        var answers = await Task.WhenAll(repositories.Select(r => AskOriginAsync(r.Path, branch, ct)));
        return [.. repositories.Zip(answers, (r, answer) => $"{r.Name}: {answer}")];
    }

    private async Task<string> AskOriginAsync(string path, string branch, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(BranchAskLimit);
        string? url = null;
        try
        {
            if (!Directory.Exists(path)) return NoAnswer(branch, "the repository's folder is not there on this computer", null);
            url = await OriginUrlAsync(path, limit.Token);
            if (url is null) return $"{branch}: no origin";
            var reference = "refs/heads/" + branch;
            string[] args = ["ls-remote", "origin", reference];
            var run = BranchAskSeam is { } seam ? await seam(path, args, limit.Token) : await Pusher.RunAsync(path, args, limit.Token);
            if (run.ExitCode != 0)
                return limit.IsCancellationRequested ? TimedOut(branch) : NoAnswer(branch, string.Join('\n', run.Stderr, run.Stdout), url);
            // ls-remote's pattern matches the end of a ref's name, so only the very ref counts.
            foreach (var line in run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('\t', 2);
                if (parts.Length == 2 && parts[1] == reference) return $"{branch} is at {parts[0]} on origin";
            }
            return $"{branch}: no such branch on origin";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOut(branch);
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return NoAnswer(branch, e.Message, url);
        }
    }

    private string TimedOut(string branch) => $"{branch}: origin did not answer (no answer within {BranchAskLimit.TotalSeconds:0} seconds)";

    private static string NoAnswer(string branch, string said, string? url)
    {
        var why = PushRefusal.OneLine(WithoutSignIn(said, url), 200);
        return $"{branch}: origin did not answer ({(why.Length > 0 ? why : "git gave no reason")})";
    }

    /// <summary>
    /// <paramref name="text"/> without a sign-in held in an address: whatever stands between "://" and the last "@" of an
    /// address, and the origin's own, also when its password holds an "@" or a "/" or git quotes it on its own.
    /// </summary>
    private static string WithoutSignIn(string text, string? url)
    {
        if (url is not null && Regex.Match(url, @"://(?<user>.*)@") is { Success: true } held)
        {
            var user = held.Groups["user"].Value;
            text = text.Replace(user + "@", "***@", StringComparison.Ordinal);
            var colon = user.IndexOf(':');
            var secret = colon < 0 ? user : user[(colon + 1)..];
            // A very short name (git) is no secret, and taking it out everywhere would garble the reason.
            if (secret.Length >= 4) text = text.Replace(secret, "***", StringComparison.Ordinal);
        }
        return Regex.Replace(text, @"://[^/\s'""]*@", "://***@");
    }
}
