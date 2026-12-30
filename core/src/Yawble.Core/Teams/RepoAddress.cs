using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>
/// Decides about a repository's address that comes from outside (a package's manifest, an old file): which part of it is kept and
/// whether it is used at all. It builds on <see cref="TeamRepos.IsAddress"/>, so what a typed address may be stays in one place.
/// Nothing here runs git or reads the network.
/// </summary>
public static partial class RepoAddress
{
    /// <summary>The one login name an ssh address may keep.</summary>
    public const string SshLogin = "git";

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9+.-]*)://([^/?#]*)([^?#]*)$", RegexOptions.Singleline)]
    private static partial Regex Hierarchical();

    [GeneratedRegex(@"^([A-Za-z0-9._-]+)@([A-Za-z0-9.-]+):([^\s]+)$")]
    private static partial Regex ScpLike();

    /// <summary>
    /// The address as it may be written and used, or null when it cannot be used: http/https lose the whole user part and keep the
    /// rest (an address with a query or a fragment is not used); ssh://, and git@host:path keep the login name <c>git</c>, and a
    /// password or another login name means not used; file:, a local or network path, white space or control characters, a host that
    /// starts with '-' and anything <see cref="TeamRepos.IsAddress"/> refuses are not used.
    /// </summary>
    public static string? Clean(string? raw)
    {
        if (raw is null) return null;
        var u = raw.Trim();
        if (u.Length == 0 || u.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || u.Contains('\\') || u.StartsWith('-')) return null;
        if (!TeamRepos.IsAddress(u)) return null;

        var scp = ScpLike().Match(u);
        if (scp.Success && !u.Contains("://", StringComparison.Ordinal))
        {
            var host = scp.Groups[2].Value;
            if (scp.Groups[1].Value != SshLogin || host.StartsWith('-') || host.Length == 0) return null;
            return u.Contains('?') || u.Contains('#') ? null : u;
        }

        var m = Hierarchical().Match(u);
        if (!m.Success) return null;
        var scheme = m.Groups[1].Value.ToLowerInvariant();
        var authority = m.Groups[2].Value;
        var path = m.Groups[3].Value;
        if (scheme is not ("http" or "https" or "ssh")) return null;
        if (u.Contains('?') || u.Contains('#')) return null;
        var at = authority.LastIndexOf('@');
        var user = at < 0 ? null : authority[..at];
        var hostPort = at < 0 ? authority : authority[(at + 1)..];
        if (hostPort.Length == 0 || hostPort.StartsWith('-') || hostPort.Contains('@')) return null;
        if (scheme == "ssh")
        {
            if (user is not null && user != SshLogin) return null; // also refuses "git:password" and any other login name
            return scheme + "://" + (user is null ? "" : user + "@") + hostPort + path;
        }
        return scheme + "://" + hostPort + path;
    }

    /// <summary>Whether the package named an address at all (so a refused one can be told to the person without quoting it).</summary>
    public static bool Given(string? raw) => !string.IsNullOrWhiteSpace(raw);
}
