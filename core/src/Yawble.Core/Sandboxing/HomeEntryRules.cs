using Yawble.Core.Teams;

namespace Yawble.Core.Sandboxing;

/// <summary>
/// Which entries of a member's home the person may delete one by one (team Settings &gt; Data), and how a path that names one
/// is read. Pure: the engine and the diagnostics use the same rules, so a path listed as removable is one the route takes.
/// </summary>
public static class HomeEntryRules
{
    /// <summary>
    /// The folder a CLI may keep its sign-in in without it being on <see cref="RunProfileCleanup.ProtectedNames"/>: the home's
    /// AppData is the member's APPDATA and LOCALAPPDATA (the GitHub CLI keeps hosts.yml in AppData\Roaming\GitHub CLI, Windows'
    /// own credential store in AppData\Roaming\Microsoft\Credentials), and .config holds gh's and gcloud's sign-in.
    /// </summary>
    public static readonly IReadOnlyList<string> SignInFolders = ["AppData", ".config"];

    /// <summary>
    /// A sign-in or state entry, never deleted whatever is asked: a protected name in any letter case, a name that begins
    /// with one and a dot (.claude.json), a folder that can hold a CLI's sign-in, or anything that looks like a credential.
    /// </summary>
    public static bool IsProtected(string name)
    {
        if (RunProfileCleanup.ProtectedNames.Contains(name)) return true;
        if (SignInFolders.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        if (RunProfileCleanup.ProtectedNames.Any(p => name.StartsWith(p + ".", StringComparison.OrdinalIgnoreCase))) return true;
        return TeamPackage.LooksLikeCredential("home/" + name);
    }

    /// <summary>
    /// Reads <c>members/&lt;member&gt;/home/&lt;entry&gt;</c>: exactly one entry directly in a home. False for an empty path, a
    /// backslash, a colon, a rooted path, a dot or dot-dot segment, an empty segment, a segment ending in a dot or a space,
    /// a control character, any other number of segments, or any other folder than members and home.
    /// </summary>
    public static bool TryParse(string? path, out string member, out string entry)
    {
        member = entry = "";
        if (string.IsNullOrEmpty(path) || path.IndexOfAny(['\\', ':']) >= 0 || path.Any(char.IsControl) || path.StartsWith('/') || Path.IsPathRooted(path)) return false;
        var parts = path.Split('/');
        if (parts.Length != 4 || parts[0] != "members" || parts[2] != "home") return false;
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p[^1] is '.' or ' ')) return false;
        member = parts[1];
        entry = parts[3];
        return true;
    }

    /// <summary>The member a path under the team's folder belongs to (<c>members/&lt;member&gt;/...</c>), or null.</summary>
    public static string? MemberOf(string path)
    {
        var parts = path.Split('/');
        return parts.Length >= 2 && parts[0] == "members" && parts[1].Length > 0 ? parts[1] : null;
    }
}
