using System.Text.RegularExpressions;

namespace Yawble.Core.Integrations;

/// <summary>
/// "Always allow read-only lookups": which `gh api` lines can only read one GitHub repository, whatever they read of it. Decided from the
/// parsed arguments alone: every option, header, path and expression must be one known here, so what it cannot read is never read-only.
/// A rule of this kind is one of two fixed patterns (<see cref="TeamPattern"/>, <see cref="AnyPattern"/>), which never match as text. Nothing here
/// runs git: whose repository it is, and what {owner}/{repo} stand for, is the caller's check.
/// </summary>
public static partial class ReadOnlyLookups
{
    /// <summary>The rule for every read-only lookup in the calling team's own repositories.</summary>
    public const string TeamPattern = "api <read-only:team>";

    /// <summary>The rule for every read-only lookup in any repository the sign-in can read.</summary>
    public const string AnyPattern = "api <read-only:any>";

    public const string Team = "team", Any = "any";

    /// <summary>What a rule pattern of this kind covers ("team" or "any"), or null for every other pattern.</summary>
    public static string? KindOf(string? pattern) => pattern?.Trim() is not { } p ? null
        : p.Equals(TeamPattern, StringComparison.OrdinalIgnoreCase) ? Team
        : p.Equals(AnyPattern, StringComparison.OrdinalIgnoreCase) ? Any : null;

    /// <summary>A line that only reads.</summary>
    /// <param name="Endpoint">The index of the endpoint among the arguments.</param>
    /// <param name="Host">The host the line names (a URL's, --hostname's), or null when it names none.</param>
    /// <param name="Owner">The owner as written, or null when the line says {owner}/{repo}.</param>
    /// <param name="Repo">The repository as written, or null with <paramref name="Owner"/>.</param>
    public sealed record Line(int Endpoint, string? Host, string? Owner, string? Repo);

    // why a line is not one, as the approval card says it
    public const string NotOneRepository = "The app is not sure this reads one GitHub repository only.";
    public const string MaySend = "This can change something on GitHub: it names a method other than GET, or sends data.";
    public const string UnknownPart = "This uses an option, header or expression the app does not know as read-only.";

    private const int MaxWords = 64;

    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "--paginate", "--slurp", "--include", "-i", "--silent" };

    /// <summary>The options with a value, by every spelling, to the one name they are counted under.</summary>
    private static readonly Dictionary<string, string> Valued = new(StringComparer.Ordinal)
    {
        ["--method"] = "--method", ["-X"] = "--method", ["--cache"] = "--cache", ["--hostname"] = "--hostname", ["--jq"] = "--jq", ["-q"] = "--jq",
        ["--template"] = "--template", ["-t"] = "--template", ["--header"] = "--header", ["-H"] = "--header",
    };

    private static readonly string[] Sends = ["-f", "-F", "--field", "--raw-field", "--input"];

    [GeneratedRegex(@"^(?:/|https://(?<host>[A-Za-z0-9.-]+)/(?<v3>api/v3/)?)?repos/(?<owner>\{owner\}|[A-Za-z0-9_.-]+)/(?<repo>\{repo\}|[A-Za-z0-9_.-]+)(?<path>/[^?]*)?(?<query>\?.*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex EndpointText();

    [GeneratedRegex(@"^[A-Za-z0-9._~!$&'()*+,;=:@/%-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PathText();

    [GeneratedRegex(@"^[A-Za-z0-9._~!$&'()*+,;=:@/?%-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex QueryText();

    /// <summary>gh's older placeholders (:owner, :repo, :branch), which it fills anywhere in an endpoint.</summary>
    [GeneratedRegex(@":(?:owner|repo|branch)\b", RegexOptions.CultureInvariant)]
    private static partial Regex OldPlaceholder();

    [GeneratedRegex(@"^(?:accept|x-github-api-version):[A-Za-z0-9 .,;=*/+_-]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HarmlessHeader();

    [GeneratedRegex(@"^(?:[0-9]{1,6}[smh])+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Duration();

    /// <summary>A host name gh can be pointed at: with a dot, no port.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();

    public static bool IsHost(string host) => HostName().IsMatch(host);

    /// <summary>Whether a word is a plain owner or repository name (never "." or "..", nor an address ending in .git).</summary>
    public static bool IsName(string name) => PlainName().IsMatch(name) && name is not ("." or "..") && !name.EndsWith(".git", StringComparison.OrdinalIgnoreCase);

    /// <summary>The line read as a read-only lookup, or null with the reason in <paramref name="why"/>.</summary>
    public static Line? Read(IReadOnlyList<string> args, out string why)
    {
        why = NotOneRepository;
        if (args.Count is < 2 or > MaxWords || args[0] != "api") return null;
        var endpoint = -1;
        string? hostname = null;
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Count; i++)
        {
            var word = args[i] ?? "";
            if (!word.StartsWith('-'))
            {
                if (endpoint >= 0) return null; // one endpoint only
                endpoint = i;
                continue;
            }
            if (Flags.Contains(word))
            {
                if (word == "-i") word = "--include";
                if (used.Add(word)) continue;
                why = UnknownPart;
                return null;
            }
            // "--name value", "--name=value", "-n value"; attached to a letter only as -XGET
            var equals = word.StartsWith("--", StringComparison.Ordinal) ? word.IndexOf('=') : -1;
            var attached = word.StartsWith("-X", StringComparison.Ordinal) && word.Length > 2;
            var option = attached ? "-X" : equals < 0 ? word : word[..equals];
            if (!Valued.TryGetValue(option, out var name))
            {
                why = Sends.Any(s => s.StartsWith("--", StringComparison.Ordinal) ? option == s : option.StartsWith(s, StringComparison.Ordinal)) ? MaySend : UnknownPart;
                return null;
            }
            var value = attached ? word[2..] : equals >= 0 ? word[(equals + 1)..] : ++i < args.Count ? args[i] : null;
            var known = name switch
            {
                _ when value is null => false,
                "--method" => value.Equals("GET", StringComparison.OrdinalIgnoreCase),
                "--header" => HarmlessHeader().IsMatch(value),
                "--cache" => Duration().IsMatch(value),
                "--hostname" => IsHost(value),
                "--jq" => GhExpressions.JqIsHarmless(value),
                _ => GhExpressions.TemplateIsHarmless(value),
            };
            if (!known || (!used.Add(name) && name != "--header"))
            {
                why = name == "--method" ? MaySend : UnknownPart;
                return null;
            }
            if (name == "--hostname") hostname = value;
        }
        return endpoint < 0 ? null : ReadEndpoint(args[endpoint] ?? "", endpoint, hostname);
    }

    private static Line? ReadEndpoint(string text, int index, string? hostname)
    {
        if (EndpointText().Match(text) is not { Success: true } m) return null;
        var (owner, repo) = (m.Groups["owner"].Value, m.Groups["repo"].Value);
        var placeholders = owner == "{owner}";
        if (placeholders != (repo == "{repo}") || (!placeholders && !(IsName(owner) && IsName(repo)))) return null;
        if (!PathIsPlain(m.Groups["path"].Value) || !QueryText().IsMatch(m.Groups["query"].Value)) return null;
        if (OldPlaceholder().IsMatch(text)) return null;

        string? host = null;
        var url = m.Groups["host"];
        if (url.Success || hostname is not null)
        {
            string[] named = [.. url.Success ? [$"https://{url.Value}/"] : Array.Empty<string>(), .. hostname is null ? [] : new[] { "--hostname", hostname }];
            if (CommitRules.HostOfLine(named) is not { } one || !IsHost(one)) return null;
            // --hostname takes the host's own name; a URL is the address of its API: api.github.com, or another host's /api/v3/
            if (hostname is not null && !hostname.Equals(one, StringComparison.OrdinalIgnoreCase)) return null;
            if (url.Success && (one == "github.com"
                    ? !url.Value.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) || m.Groups["v3"].Success
                    : !m.Groups["v3"].Success)) return null;
            host = one;
        }
        return placeholders ? new Line(index, host, null, null) : new Line(index, host, owner, repo);
    }

    /// <summary>
    /// Whether what follows the repository stays below it: known characters, and read once more after decoding %XX no empty, "." or ".." part, no
    /// backslash, and nothing encoded twice. An encoded dot is refused wherever it stands.
    /// </summary>
    private static bool PathIsPlain(string path)
    {
        if (path.Length == 0) return true;
        if (!PathText().IsMatch(path) || path.Contains("%2e", StringComparison.OrdinalIgnoreCase)) return false;
        var decoded = Uri.UnescapeDataString(path);
        if (decoded.Contains('%') || decoded.Contains('\\') || decoded.Any(char.IsControl)) return false;
        return decoded[1..].Split('/').All(part => part is not ("" or "." or ".."));
    }

    /// <summary>The arguments with {owner}/{repo} replaced by the checked repository, so gh has nothing left to fill in by its own rules.</summary>
    public static IReadOnlyList<string> Fixed(IReadOnlyList<string> args, Line line, string owner, string repo)
    {
        if (line.Owner is not null) return args;
        return With(args, line, args[line.Endpoint].Replace("{owner}/{repo}", $"{owner}/{repo}", StringComparison.Ordinal));
    }

    /// <summary>The arguments with the endpoint's %XX decoded, as GitHub reads it. For checks only, never to run.</summary>
    public static IReadOnlyList<string> Decoded(IReadOnlyList<string> args, Line line) => With(args, line, Uri.UnescapeDataString(args[line.Endpoint]));

    /// <summary>
    /// The other ways to write a lookup, for the rules that ask or refuse: a rule is about the lookup however it and the line write the address.
    /// The repository by name and, for one of the team's, as the placeholders; after "repos/", "/repos/" and the full URL of the host's API; the
    /// path as typed and decoded; each with the line's options and without any. For checks only, never to run.
    /// </summary>
    /// <param name="args">The arguments as typed.</param>
    /// <param name="host">The host the lookup goes to, or null when its repository could not be resolved.</param>
    /// <param name="repository">The repository ("owner/repo") it reads, or null when it could not be resolved: then it is read as typed.</param>
    /// <param name="teamRepo">Whether that is one of the team's: each of them is what the placeholders stand for in its own checkout.</param>
    public static IReadOnlyList<IReadOnlyList<string>> Readings(IReadOnlyList<string> args, Line line, string? host, string? repository, bool teamRepo)
    {
        var whole = args[line.Endpoint];
        if (EndpointText().Match(whole) is not { Success: true } m) return [args];
        var (owner, repo) = (m.Groups["owner"], m.Groups["repo"]);
        string[] names = repository is null ? [$"{owner.Value}/{repo.Value}"] : teamRepo ? [repository, "{owner}/{repo}", ":owner/:repo"] : [repository];
        string[] starts = [whole[..owner.Index], "repos/", "/repos/", .. host is null ? [] : ApiAddresses(host).Select(a => a + "repos/")];
        var rest = whole[(repo.Index + repo.Length)..];
        var addresses = (from start in starts from name in names from end in new[] { rest, Uri.UnescapeDataString(rest) } select start + name + end)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList(); // patterns match in any letter case
        return [.. addresses.Select(a => With(args, line, a)), .. addresses.Select(a => new[] { "api", a })];
    }

    /// <summary>The address of a host's API: github.com's own, another host's /api/v3/, and for a company's own part of ghe.com also api.(its name).</summary>
    private static string[] ApiAddresses(string host) =>
        host == "github.com" ? ["https://api.github.com/"]
        : host.EndsWith(".ghe.com", StringComparison.OrdinalIgnoreCase) ? [$"https://{host}/api/v3/", $"https://api.{host}/"]
        : [$"https://{host}/api/v3/"];

    private static IReadOnlyList<string> With(IReadOnlyList<string> args, Line line, string endpoint)
    {
        var list = args.ToList();
        list[line.Endpoint] = endpoint;
        return list;
    }
}
