using System.Text.RegularExpressions;
using Yawble.Core.Tasks;

namespace Yawble.Core.Integrations;

/// <summary>
/// "Always allow, any commit": a passthrough line (gh api, az rest, any api / rest / graphql) whose only changing part is a
/// commit sha is remembered as its shape, the line with that one value replaced by <see cref="Token"/>. A shape matches a later
/// call when every other word is identical (same order, same case) and the commit word is a commit of the team's repository
/// that the line names (checked by the caller). Nothing here runs git: this is the reading of the words only.
/// </summary>
public static partial class CommitRules
{
    /// <summary>The word a shape holds where the commit was.</summary>
    public const string Token = "<commit>";

    /// <summary>The most words a line may have to be remembered as a shape.</summary>
    private const int MaxWords = 64;

    /// <summary>A shape: the pattern, the index of its commit word, that word's text before the commit, the commit and the owner/repo the line names (lower case).</summary>
    public sealed record ShapeOf(string Shape, int Index, string Prefix, string Commit, string OwnerRepo);

    /// <summary>What a call's line is when a shape matches it: the commit word's value and the owner/repo the line names (lower case).</summary>
    public sealed record CommitMatch(string Value, string OwnerRepo);

    /// <summary>Whether a rule pattern is a shape (holds the commit word).</summary>
    public static bool IsCommitPattern(string? pattern) => pattern?.Contains(Token, StringComparison.Ordinal) == true;

    private static List<string> Words(IReadOnlyList<string> args) => args.Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).ToList();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]*$")]
    private static partial Regex PlainWord();

    /// <summary>"repos/&lt;owner&gt;/&lt;repo&gt;" anywhere in a word (a path, a URL), the repository ending at a '/', '?', '#' or the word's end.</summary>
    [GeneratedRegex(@"(?:^|/)repos/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)(?=$|[/?#])", RegexOptions.CultureInvariant)]
    private static partial Regex ReposPath();

    [GeneratedRegex(@"force\s*=(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForceField();

    /// <summary>Whether the line is a passthrough: its leading plain words name api, rest or graphql.</summary>
    private static bool IsPassthroughLine(IReadOnlyList<string> words) =>
        CliCatalog.IsPassthrough(string.Join(' ', words.TakeWhile(w => PlainWord().IsMatch(w))));

    /// <summary>
    /// Whether a line forces: --force (or any option starting so, --force-with-lease), a field force= with any value but false
    /// (-f / -F / --field / --raw-field, separate or attached, any letter case), a "force" key in JSON text, or a '+' refspec
    /// (a word or a value starting with '+'). Errs on the safe side: such a line is never a shape and never matches one.
    /// </summary>
    public static bool Forces(IReadOnlyList<string> args)
    {
        foreach (var w in Words(args))
        {
            if (w.StartsWith("--force", StringComparison.OrdinalIgnoreCase) || w.StartsWith('+')) return true;
            if (w.Contains("\"force\"", StringComparison.OrdinalIgnoreCase)) return true;
            if (ForceField().Match(w) is { Success: true } m && !string.Equals(m.Groups[1].Value.Trim(), "false", StringComparison.Ordinal)) return true;
            var eq = w.IndexOf('=');
            if (eq >= 0 && w[(eq + 1)..].TrimStart('=').StartsWith('+')) return true;
        }
        return false;
    }

    /// <summary>
    /// The one owner/repo a line names ("repos/&lt;owner&gt;/&lt;repo&gt;" in a path or URL), lower case; null when it names none,
    /// two different ones, or a placeholder ({owner}).
    /// </summary>
    public static string? OwnerRepo(IReadOnlyList<string> args)
    {
        string? found = null;
        foreach (var w in Words(args))
            foreach (Match m in ReposPath().Matches(w))
            {
                var repo = m.Groups[2].Value;
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
                var name = $"{m.Groups[1].Value}/{repo}".ToLowerInvariant();
                if (found is not null && found != name) return null;
                found = name;
            }
        return found;
    }

    /// <summary>
    /// The owner/repo of a remote address (its last two path segments, ".git" dropped), lower case: https://github.com/o/r.git,
    /// git@github.com:o/r.git, ssh://git@host/o/r. Null for a local path, a file:// address or nothing.
    /// </summary>
    public static string? OwnerRepoOfOrigin(string? origin)
    {
        var a = origin?.Trim();
        if (string.IsNullOrEmpty(a) || Teams.RepoHost.HostOf(a) is null) return null;
        string path;
        if (a.Contains("://", StringComparison.Ordinal)) path = Uri.TryCreate(a, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";
        else path = a[(a.IndexOf(':') + 1)..];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var repo = parts[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[^1][..^4] : parts[^1];
        return repo.Length == 0 ? null : $"{parts[^2]}/{repo}".ToLowerInvariant();
    }

    /// <summary>
    /// The shape of a line, or null. Only for a passthrough line that does not force, reads no body from a file (--input), names one
    /// owner/repo, and has exactly one value that is a hex sha of 7 to 40 characters: a whole word, or the value of key=value. Whether
    /// the owner/repo is one of the team's repositories and whether a floor refuses the line is the caller's check.
    /// </summary>
    public static ShapeOf? Shape(IReadOnlyList<string> args)
    {
        var words = Words(args);
        if (words.Count is 0 or > MaxWords || !IsPassthroughLine(words) || Forces(words)) return null;
        if (words.Any(w => w.Contains('<') || w.Contains('>') || w.Contains('*') || w.StartsWith("--input", StringComparison.OrdinalIgnoreCase))) return null;
        (int Index, string Prefix, string Value)? hit = null;
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            (int, string, string)? here = null;
            if (TaskParams.IsHexSha(w)) here = (i, "", w);
            else if (w.IndexOf('=') is > 0 and var eq && TaskParams.IsHexSha(w[(eq + 1)..])) here = (i, w[..(eq + 1)], w[(eq + 1)..]);
            if (here is null) continue;
            if (hit is not null) return null; // a second sha: which one changes is not known
            hit = here;
        }
        if (hit is not { } h || OwnerRepo(words) is not { } ownerRepo) return null;
        var shaped = words.ToList();
        shaped[h.Index] = h.Prefix + Token;
        var shape = string.Join(' ', shaped);
        if (CliRules.Problem(shape, Decisions.Allow) is not null) return null;
        return new ShapeOf(shape, h.Index, h.Prefix, h.Value, ownerRepo);
    }

    /// <summary>
    /// Whether a shape matches a call: the same number of words, every word but the commit word identical (ordinal), the commit word
    /// its text around the token with a non-empty value in its place, the line a passthrough that does not force and names one
    /// owner/repo. Returns the value (not yet checked to be a commit) and the owner/repo, or null.
    /// </summary>
    public static CommitMatch? Match(string pattern, IReadOnlyList<string> args)
    {
        var parts = (pattern ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = Words(args);
        if (parts.Length != words.Count || parts.Length == 0) return null;
        var at = -1;
        for (var i = 0; i < parts.Length; i++)
        {
            var first = parts[i].IndexOf(Token, StringComparison.Ordinal);
            if (first < 0) continue;
            if (at >= 0 || parts[i].IndexOf(Token, first + 1, StringComparison.Ordinal) >= 0) return null; // one commit word only
            at = i;
        }
        if (at < 0) return null;
        for (var i = 0; i < parts.Length; i++)
            if (i != at && !string.Equals(parts[i], words[i], StringComparison.Ordinal)) return null;
        var cut = parts[at].IndexOf(Token, StringComparison.Ordinal);
        var (prefix, suffix) = (parts[at][..cut], parts[at][(cut + Token.Length)..]);
        var word = words[at];
        if (word.Length <= prefix.Length + suffix.Length || !word.StartsWith(prefix, StringComparison.Ordinal) || !word.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var value = word[prefix.Length..^suffix.Length];
        if (!IsPassthroughLine(words) || Forces(words) || OwnerRepo(words) is not { } ownerRepo) return null;
        return new CommitMatch(value, ownerRepo);
    }
}
