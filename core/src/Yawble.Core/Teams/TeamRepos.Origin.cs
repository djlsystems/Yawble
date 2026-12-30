using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>What setting a repository's address gave: the repository's name as the team has it, and the address that was set.</summary>
public sealed record RepoOriginSet(string Name, string Url);

public sealed partial class TeamRepos
{
    [GeneratedRegex(@"^(?<scheme>[A-Za-z][A-Za-z0-9+.-]*)://(?<authority>[^/?#]*)", RegexOptions.Singleline)]
    private static partial Regex AuthorityOf();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+@[A-Za-z0-9.-]+:[^\s]+$")]
    private static partial Regex ScpAddress();

    [GeneratedRegex(@"^[A-Za-z0-9._+-]+$")]
    private static partial Regex SshLoginOnly();

    /// <summary>
    /// Why a typed address may not be set as a repository's origin, or null when it may. The refusal never repeats the address.
    /// It follows <see cref="IsAddress"/>; an http(s) address with a user name, password or token (in the address or in its query)
    /// is refused, not cut, and an ssh address may name a login but not a password. <see cref="RepoAddress.Clean"/> cuts, so it
    /// is not the check for an address someone typed.
    /// </summary>
    public static string? TypedOriginRefusal(string? url)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0 || !IsAddress(u) || u.Contains('\\') || u.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return NotAnAddress;
        const string credential = "an address with a user name, password or token in it is not kept: give the address without it and sign in to it with git on this computer";
        var m = AuthorityOf().Match(u);
        if (!m.Success)
        {
            // Only git@host:path is known without "://"; anything else Uri happens to accept is refused.
            if (u.Contains("://", StringComparison.Ordinal) || !ScpAddress().IsMatch(u)) return NotAnAddress;
            return u.Contains('?') || u.Contains('#') ? credential : null;
        }
        var scheme = m.Groups["scheme"].Value.ToLowerInvariant();
        var authority = m.Groups["authority"].Value;
        if (authority.Length == 0 && scheme is "http" or "https" or "ssh") return NotAnAddress;
        if (scheme is "http" or "https")
        {
            if (authority.Contains('@') || u.Contains('?') || u.Contains('#')) return credential;
        }
        else if (scheme == "ssh")
        {
            if (u.Contains('?') || u.Contains('#')) return credential;
            var at = authority.LastIndexOf('@');
            if (at >= 0 && !SshLoginOnly().IsMatch(authority[..at]))
                return "an ssh address with a password in it is not kept: give the address without it and use an ssh key";
        }
        else if (scheme == "file")
        {
            if (authority.Contains('@')) return credential;
        }
        return null;
    }

    /// <summary>
    /// Sets origin of a repository that has none (<paramref name="repo"/>: an extra's name; null, empty or "main": the main one). Under the
    /// team's lock; it only writes the remote, it asks nothing of the network. <see cref="ArgumentException"/>: not an address, or no such
    /// repository; <see cref="TeamGitRefusal"/> "has_origin": it has one already (never replaced); <see cref="GitException"/>: git failed.
    /// No message holds the address.
    /// </summary>
    public async Task<RepoOriginSet> SetOriginAsync(long teamId, string? repo, string url, CancellationToken ct = default)
    {
        if (TypedOriginRefusal(url) is { } why) throw new ArgumentException(why);
        var typed = url.Trim();
        var gate = _teamLocks.GetOrAdd(teamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var path = HostRepoPath(teamId, repo, out var name);
            if (path is null || !Directory.Exists(path)) throw new ArgumentException($"the team has no repository named {name}");
            if (await OriginOfAsync(path, ct) is not null)
                throw new TeamGitRefusal("has_origin", $"{name} has an address already; it is not replaced here");
            var r = await Git.TryRunAsync(path, ["remote", "add", "origin", "--", typed], ct);
            if (r.ExitCode != 0)
                throw new GitException($"git could not set the address of {name}");
            return new RepoOriginSet(name, typed);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// A usable address for an extra repository that has no origin, from where it was added (its stored source), or null.
    /// A user name, password or token in it is cut.
    /// </summary>
    public static string? SuggestedOrigin(string? source) => RepoAddress.Clean(source);
}
