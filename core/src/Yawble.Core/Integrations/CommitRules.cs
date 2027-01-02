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

    /// <summary>A shape: the pattern, the index of its commit word, that word's text before the commit, the commit and the repository the line names ("host/owner/repo", lower case).</summary>
    public sealed record ShapeOf(string Shape, int Index, string Prefix, string Commit, string Repo);

    /// <summary>What a call's line is when a shape matches it: the commit word's value and the repository the line names ("host/owner/repo", lower case).</summary>
    public sealed record CommitMatch(string Value, string Repo);

    /// <summary>Whether a rule pattern is a shape (holds the commit word).</summary>
    public static bool IsCommitPattern(string? pattern) => pattern?.Contains(Token, StringComparison.Ordinal) == true;

    private static List<string> Words(IReadOnlyList<string> args) => args.Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).ToList();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]*$")]
    private static partial Regex PlainWord();

    /// <summary>"repos/&lt;owner&gt;/&lt;repo&gt;" anywhere in a word (a path, a URL), the repository ending at a '/', '?', '#' or the word's end.</summary>
    [GeneratedRegex(@"(?:^|/)repos/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)(?=$|[/?#])", RegexOptions.CultureInvariant)]
    private static partial Regex ReposPath();

    /// <summary>Whether the line is a passthrough: its leading plain words name api, rest or graphql.</summary>
    internal static bool IsPassthroughLine(IReadOnlyList<string> words) =>
        CliCatalog.IsPassthrough(string.Join(' ', words.TakeWhile(w => PlainWord().IsMatch(w))));

    /// <summary>The only words holding "force" that do not force: the field force=false, separate or attached to -f / -F.</summary>
    private static readonly string[] NotForcing = ["force=false", "-fforce=false", "-Fforce=false"];

    /// <summary>
    /// Whether a line forces: any word holding "force" in any letter case (--force, --force-with-lease, force=true, force[]=true,
    /// a "force" JSON key, a GraphQL force:true), except exactly the field force=false; or a '+' refspec (a word or a value
    /// starting with '+'). Errs on the safe side: such a line is never a shape and never matches one.
    /// </summary>
    public static bool Forces(IReadOnlyList<string> args)
    {
        foreach (var w in Words(args))
        {
            if (w.StartsWith('+')) return true;
            if (w.Contains("force", StringComparison.OrdinalIgnoreCase) && !NotForcing.Contains(w, StringComparer.Ordinal)) return true;
            var eq = w.IndexOf('=');
            if (eq >= 0 && w[(eq + 1)..].TrimStart('=').StartsWith('+')) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a line reads part of what it sends from a file or stdin, which the words do not show: a body (--input, any letter
    /// case), a field value starting with '@' (gh reads -F/--field key=@path from that file, @- from stdin; any word holding "=@",
    /// separate or attached to the flag), or a word that itself starts with '@'. Such a line is never a shape and never matches one.
    /// </summary>
    public static bool ReadsFile(IReadOnlyList<string> args) =>
        Words(args).Any(w => w.StartsWith('@') || w.Contains("=@", StringComparison.Ordinal) || w.StartsWith("--input", StringComparison.OrdinalIgnoreCase));

    /// <summary>The check Shape and Match both make on a whole line: a passthrough that does not force and reads nothing from a file.</summary>
    private static bool Shapeable(List<string> words) => IsPassthroughLine(words) && !Forces(words) && !ReadsFile(words);

    /// <summary>A host as compared here: lower case, GitHub's own names (api., www., ssh.) as github.com.</summary>
    private static string NormalHost(string host)
    {
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        return h is "api.github.com" or "www.github.com" or "ssh.github.com" ? "github.com" : h;
    }

    /// <summary>
    /// The host a line sends to: the host of every full URL in it and of --hostname (separate or attached with '=', any letter case)
    /// must be one and the same; github.com when it names none. Null when they differ or one cannot be read.
    /// </summary>
    public static string? HostOfLine(IReadOnlyList<string> args)
    {
        var words = Words(args);
        string? found = null;
        bool Add(string host)
        {
            if (host.Length == 0) return false;
            var h = NormalHost(host);
            if (found is not null && found != h) return false;
            found = h;
            return true;
        }
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.StartsWith("--hostname", StringComparison.OrdinalIgnoreCase))
            {
                if (w.Length == "--hostname".Length)
                {
                    if (i + 1 >= words.Count || !Add(words[++i])) return null;
                }
                else if (w["--hostname".Length] != '=' || !Add(w[("--hostname".Length + 1)..])) return null;
                continue;
            }
            for (var at = w.IndexOf("://", StringComparison.Ordinal); at >= 0; at = w.IndexOf("://", at + 3, StringComparison.Ordinal))
            {
                var start = at;
                while (start > 0 && (char.IsAsciiLetterOrDigit(w[start - 1]) || w[start - 1] is '+' or '.' or '-')) start--;
                if (start == at || !Uri.TryCreate(w[start..], UriKind.Absolute, out var uri) || uri.IsFile || uri.Host.Length == 0) return null;
                if (!Add(uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}")) return null;
            }
        }
        return found ?? "github.com";
    }

    /// <summary>
    /// The one repository a line names: its host (<see cref="HostOfLine"/>) and "repos/&lt;owner&gt;/&lt;repo&gt;" in a path or URL,
    /// as "host/owner/repo", lower case; null when it names none, two different ones, a placeholder ({owner}), or no one host.
    /// </summary>
    public static string? Repo(IReadOnlyList<string> args)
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
        return found is null || HostOfLine(args) is not { } host ? null : $"{host}/{found}";
    }

    /// <summary>
    /// The repository of a remote address as "host/owner/repo" (its host, then its last two path segments, ".git" dropped), lower
    /// case: https://github.com/o/r.git, git@github.com:o/r.git, ssh://git@host/o/r. Null for a local path, a file:// address or nothing.
    /// </summary>
    public static string? RepoOfOrigin(string? origin) =>
        PartsOfOrigin(origin) is { } o ? $"{o.Host}/{o.Owner}/{o.Repo}".ToLowerInvariant() : null;

    /// <summary>The host (as compared here), owner and repository of a remote address, the last two in the letter case it has them; null as <see cref="RepoOfOrigin"/>.</summary>
    public static (string Host, string Owner, string Repo)? PartsOfOrigin(string? origin)
    {
        var a = origin?.Trim();
        if (string.IsNullOrEmpty(a) || Teams.RepoHost.HostOf(a) is not { } host) return null;
        string path;
        if (a.Contains("://", StringComparison.Ordinal)) path = Uri.TryCreate(a, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";
        else path = a[(a.IndexOf(':') + 1)..];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var repo = parts[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[^1][..^4] : parts[^1];
        return repo.Length == 0 ? null : (NormalHost(host), parts[^2], repo);
    }

    /// <summary>
    /// The shape of a line, or null. Only for a passthrough line that does not force, reads nothing from a file (<see cref="ReadsFile"/>), names one
    /// owner/repo, and has exactly one value that is a hex sha of 7 to 40 characters: a whole word, or the value of key=value. Whether
    /// the owner/repo is one of the team's repositories and whether a floor refuses the line is the caller's check.
    /// </summary>
    public static ShapeOf? Shape(IReadOnlyList<string> args)
    {
        var words = Words(args);
        if (words.Count is 0 or > MaxWords || !Shapeable(words)) return null;
        if (words.Any(w => w.Contains('<') || w.Contains('>') || w.Contains('*'))) return null;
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
        if (hit is not { } h || Repo(words) is not { } repo) return null;
        var shaped = words.ToList();
        shaped[h.Index] = h.Prefix + Token;
        var shape = string.Join(' ', shaped);
        if (CliRules.Problem(shape, Decisions.Allow) is not null) return null;
        return new ShapeOf(shape, h.Index, h.Prefix, h.Value, repo);
    }

    /// <summary>Long options that send a body or fields (and so make gh POST): --field, --raw-field, --input, az rest's --body. A shortened spelling counts too.</summary>
    private static readonly string[] SendsOptions = ["--field", "--raw-field", "--input", "--body"];

    /// <summary>Short options that send a body or fields, alone or bundled: gh's -f / -F, az rest's -b.</summary>
    private static readonly char[] SendsLetters = ['f', 'F', 'b'];

    /// <summary>Whether a method value is GET (any letter case), the only method a read-only line may name.</summary>
    private static bool IsGet(string? value) => string.Equals(value, "GET", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a line can only read, so "Always allow this exact line" may remember it: a passthrough (api, rest) that does not
    /// force and reads nothing from a file (<see cref="Shapeable"/>), names one repository (<see cref="Repo"/>: one host, one
    /// owner/repo), and has no method but GET (-X / --method / az's -m, separate, attached or with '='), no field or body
    /// (-f, -F, --field, --raw-field, --input, --body, also bundled or shortened), no lone "-" (stdin), nothing about graphql or a
    /// mutation, and no word that holds a space, '*', '&lt;' or '&gt;' (the words must read back as the same line). Whether the
    /// repository is the team's and whether a floor refuses the line is the caller's check. Errs on the safe side: an option it
    /// cannot read refuses the line.
    /// </summary>
    public static bool ReadOnlyLine(IReadOnlyList<string> args)
    {
        if (args.Any(a => a is null)) return false;
        var words = Words(args);
        if (words.Count is 0 or > MaxWords || !Shapeable(words) || Repo(words) is null) return false;
        if (words.Any(w => w == "-" || w.Any(char.IsWhiteSpace) || w.IndexOfAny(['*', '<', '>']) >= 0)) return false;
        if (words.Any(w => w.Contains("graphql", StringComparison.OrdinalIgnoreCase) || w.Contains("mutation", StringComparison.OrdinalIgnoreCase)
                           || w.Contains("GH_HOST", StringComparison.OrdinalIgnoreCase))) return false;
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w == "--") continue;
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = w.IndexOf('=');
                var name = eq < 0 ? w : w[..eq];
                if (name.Length < 3) return false;
                if (SendsOptions.Any(o => o.StartsWith(name, StringComparison.OrdinalIgnoreCase))) return false;
                if ("--method".StartsWith(name, StringComparison.OrdinalIgnoreCase))
                {
                    var value = eq >= 0 ? w[(eq + 1)..] : ++i < words.Count ? words[i] : null;
                    if (!IsGet(value)) return false;
                }
                continue;
            }
            if (w.Length < 2 || w[0] != '-') continue;
            var letters = w[1..];
            if (letters[0] is 'X' or 'm')
            {
                var value = letters.Length == 1 ? ++i < words.Count ? words[i] : null : letters[1..].TrimStart('=');
                if (!IsGet(value)) return false;
                continue;
            }
            // a bundle that ends in a method or holds a field letter ("-iX", "-if")
            if (letters.IndexOfAny([.. SendsLetters, 'X', 'm']) >= 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Whether a rule pattern is a read-only exact line (<see cref="ReadOnlyLine"/> of its words): such a rule matches only a call
    /// with the very same words, in the same order and letter case (<see cref="SameWords"/>), never a longer or reworded line.
    /// </summary>
    public static bool IsReadOnlyPattern(string? pattern) =>
        pattern is not null && !pattern.Contains('*') && !IsCommitPattern(pattern) && ReadOnlyLine(pattern.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether a call's words are exactly the pattern's words (ordinal, one argument per word).</summary>
    public static bool SameWords(string pattern, IReadOnlyList<string> args)
    {
        if (args.Any(a => a is null)) return false;
        var parts = pattern.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = Words(args);
        return parts.Length == words.Count && parts.Zip(words).All(p => string.Equals(p.First, p.Second, StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether a shape matches a call: the same number of words, every word but the commit word identical (ordinal), the commit word
    /// its text around the token with a non-empty value in its place that does not start with '@' (gh reads -F x=@path from a file)
    /// and holds no '&lt;' or '&gt;', the line a passthrough that does not force, reads nothing from a file and names one repository. Returns the value (not yet
    /// checked to be a commit) and the repository, or null.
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
        if (value.StartsWith('@') || value.Contains('<') || value.Contains('>')) return null;
        if (!Shapeable(words) || Repo(words) is not { } repo) return null;
        return new CommitMatch(value, repo);
    }
}
