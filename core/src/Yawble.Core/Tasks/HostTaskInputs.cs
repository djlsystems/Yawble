using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Yawble.Core.Tasks;

/// <summary>
/// What a host program's result depends on: the repository files its <see cref="HostTaskDef.Inputs"/> pick, as they are at a
/// commit, with the program, its command and the values of its parameters. Two runs with the same input hash ran on the same
/// bytes, so a pass of one stands for the other.
/// </summary>
public static class HostTaskInputs
{
    public const int FormatVersion = 1;

    /// <summary>
    /// The stable hash (lower-case hex SHA-256) over the sorted paths of the files <paramref name="inputs"/> pick in
    /// <paramref name="tree"/> and their blob ids, the program name, the command and the values (sorted by name).
    /// Without inputs every file of the tree is picked. The commit itself is not part of it: the same files at another
    /// commit hash the same. <paramref name="values"/> are the parameter values that change what runs; a parameter that names
    /// a commit is left out by the caller, as the tree already is that commit.
    /// </summary>
    public static string Hash(IReadOnlyList<string> inputs, TrackedTree tree, string program, string command, IReadOnlyDictionary<string, string>? values)
    {
        var sb = new StringBuilder();
        sb.Append("yawble-inputs/").Append(FormatVersion).Append('\n');
        sb.Append("program ").Append(program).Append('\n');
        sb.Append("command ").Append(command).Append('\n');
        foreach (var (name, value) in (values ?? new Dictionary<string, string>()).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.Append("value ").Append(name).Append('=').Append(value).Append('\n');
        foreach (var (path, blob) in Pick(inputs, tree))
            sb.Append("file ").Append(path).Append('\0').Append(blob).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>The files <paramref name="inputs"/> pick, as (path, blob id) sorted by path.</summary>
    public static IReadOnlyList<(string Path, string Blob)> Pick(IReadOnlyList<string> inputs, TrackedTree tree)
    {
        var rules = Compile(inputs);
        return [.. tree.Files.Where(kv => rules.Picks(kv.Key)).Select(kv => (kv.Key, kv.Value)).OrderBy(f => f.Key, StringComparer.Ordinal)];
    }

    /// <summary>Whether <paramref name="inputs"/> pick the repository-relative <paramref name="path"/> ('/' between folders).</summary>
    public static bool Picks(IReadOnlyList<string> inputs, string path) => Compile(inputs).Picks(path);

    private static Rules Compile(IReadOnlyList<string> inputs)
    {
        var include = new List<Regex>();
        var exclude = new List<Regex>();
        foreach (var raw in inputs)
        {
            var g = raw.Trim();
            if (g.Length == 0) continue;
            if (g[0] == '!') exclude.Add(Glob(g[1..]));
            else include.Add(Glob(g));
        }
        return new Rules(include, exclude);
    }

    private sealed class Rules(List<Regex> include, List<Regex> exclude)
    {
        // Only exclusions (or nothing) start from every file.
        public bool Picks(string path) =>
            (include.Count == 0 || include.Any(r => r.IsMatch(path))) && !exclude.Any(r => r.IsMatch(path));
    }

    /// <summary>"**" crosses folders, "*" and "?" stay inside one; "dir/**" is the whole folder, "**/x" is x at any depth, root included.</summary>
    private static Regex Glob(string glob)
    {
        glob = glob.Trim().TrimStart('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                var slashAfter = i + 2 < glob.Length && glob[i + 2] == '/';
                if (slashAfter) { sb.Append("(?:.*/)?"); i += 2; }
                else { sb.Append(".*"); i++; }
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }
}
