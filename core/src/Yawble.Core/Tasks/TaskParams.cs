using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Teams;

namespace Yawble.Core.Tasks;

/// <summary>
/// What one run's values came to: the arguments with each parameter's place filled, the value passed for each parameter
/// (a commit as its full sha), and the index in <see cref="Args"/> of each parameter's argument, in the order the
/// parameters are declared.
/// </summary>
public sealed record ParamFill(IReadOnlyList<string> Args, IReadOnlyList<(string Name, string Value)> Passed, IReadOnlyList<int> Indexes)
{
    /// <summary>The values as JSON {name: value-as-passed}, in declared order; null when the task has no parameters.</summary>
    public string? ValuesJson => Passed.Count == 0 ? null : ValuesObject().ToJsonString();

    public JsonObject ValuesObject()
    {
        var o = new JsonObject();
        foreach (var (name, value) in Passed) o[name] = value;
        return o;
    }

    /// <summary>" with commit=â€¦ n=â€¦", or nothing for a task without parameters.</summary>
    public string Shown => Passed.Count == 0 ? "" : " with " + string.Join(", ", Passed.Select(p => $"{p.Name}={p.Value}"));

    /// <summary>A task without parameters: its arguments as they are.</summary>
    public static ParamFill None(HostTaskDef def) => new(def.Args, [], []);
}

/// <summary>
/// The checks a run's values pass before anything runs or is asked, and the parameters as JSON. A missing, extra or
/// failing value is refused with one sentence; nothing runs and nobody is asked.
/// </summary>
public static partial class TaskParams
{
    /// <summary>How many characters of a refused value its refusal repeats.</summary>
    public const int ShownValueLength = 60;

    [GeneratedRegex("^[0-9a-fA-F]{7,40}$")]
    private static partial Regex HexSha();

    [GeneratedRegex("^([0-9a-f]{40}|[0-9a-f]{64})$")]
    private static partial Regex FullSha();

    /// <summary>The parameters as JSON (each {name, kind} with min and max for an int and choices for a choice), in declared order.</summary>
    public static JsonArray Json(IReadOnlyList<TaskParam> ps) => new(ps.Select(p =>
    {
        var o = new JsonObject { ["name"] = p.Name, ["kind"] = p.Kind };
        if (p.Min is not null) o["min"] = p.Min;
        if (p.Max is not null) o["max"] = p.Max;
        if (p.Choices is { Count: > 0 } c) o["choices"] = new JsonArray(c.Select(x => (JsonNode?)x).ToArray());
        return (JsonNode?)o;
    }).ToArray());

    /// <summary>
    /// Reads params: [{name, kind, min, max, choices}]. Null or absent: none. The shape is checked here; what the values
    /// mean (names, kinds, ranges, choices) is checked by <see cref="HostTaskRules.Validate"/>.
    /// </summary>
    public static TaskParam[] Parse(JsonNode? n)
    {
        if (n is null) return [];
        if (n is not JsonArray a) throw new ArgumentException("params is a list of {name, kind, min, max, choices}");
        var list = new List<TaskParam>();
        foreach (var item in a)
        {
            if (item is not JsonObject o) throw new ArgumentException("params is a list of {name, kind, min, max, choices}");
            if (o.Select(kv => kv.Key).FirstOrDefault(k => k is not ("name" or "kind" or "min" or "max" or "choices")) is { } extra)
                throw new ArgumentException($"a parameter has no '{extra}': it is {{name, kind, min, max, choices}}");
            static string Text(JsonObject o, string key) =>
                o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : o[key] is null ? "" : throw new ArgumentException($"a parameter's {key} is text");
            static long? Whole(JsonObject o, string key, string name) => o[key] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<long>(out var l) => l,
                JsonValue v when v.TryGetValue<int>(out var i) => i,
                JsonValue v when v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= long.MinValue and <= long.MaxValue => (long)d,
                JsonValue v when v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) => l,
                _ => throw new ArgumentException($"the parameter {name}: {key} is a whole number"),
            };
            var name = Text(o, "name");
            string[] choices = o["choices"] switch
            {
                null => [],
                JsonArray c => [.. c.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new ArgumentException($"the parameter {name}: choices is a list of texts"))],
                _ => throw new ArgumentException($"the parameter {name}: choices is a list of texts"),
            };
            list.Add(new TaskParam(name, Text(o, "kind").ToLowerInvariant()) { Min = Whole(o, "min", name), Max = Whole(o, "max", name), Choices = choices });
        }
        return [.. list];
    }

    /// <summary>
    /// Reads values: {name: value}; each value is text or a number (kept as its JSON text, so 5.0 stays "5.0" and is not a
    /// whole number). Null or absent: none given.
    /// </summary>
    public static Dictionary<string, string>? ParseValues(JsonNode? n)
    {
        if (n is null) return null;
        if (n is not JsonObject o) throw new ArgumentException("values is an object {name: value}, one value per parameter");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, v) in o)
            values[key] = v switch
            {
                JsonValue jv when jv.TryGetValue<string>(out var s) => s,
                JsonValue jv when jv.GetValueKind() == System.Text.Json.JsonValueKind.Number => jv.ToJsonString(),
                _ => throw new ArgumentException($"values: the value of {key} is text or a number"),
            };
        return values;
    }

    /// <summary>
    /// The arguments pinning looks at: the arguments without the parameters' places, and every choice of a choice parameter
    /// (a choice that names a file pins that file, as an argument naming it does).
    /// </summary>
    public static IReadOnlyList<string> PinArgs(HostTaskDef def)
    {
        if (def.Params.Count == 0) return def.Args;
        var places = def.Params.Select(p => p.Placeholder).ToHashSet(StringComparer.Ordinal);
        return [.. def.Args.Where(a => !places.Contains(a)), .. def.Params.Where(p => p.Kind == ParamKinds.Choice).SelectMany(p => p.Choices)];
    }

    /// <summary>
    /// Checks a run's values against the task's parameters and fills their places. Returns the fill, or the refusal: one
    /// sentence, never more. <paramref name="git"/> is the task's own repository (a commit resolves there or not at all);
    /// <paramref name="team"/> is the team's name (its branches are team/&lt;team&gt; and members/&lt;team&gt;/*).
    /// </summary>
    public static async Task<(ParamFill? Fill, string? Refusal)> FillAsync(HostTaskDef def, IReadOnlyDictionary<string, string>? values, RepoGit? git, string? team,
        CancellationToken ct)
    {
        var given = values ?? new Dictionary<string, string>();
        if (def.Params.Count == 0)
            return given.Count == 0
                ? (ParamFill.None(def), null)
                : (null, $"it has no parameters, so it takes no values (given: {string.Join(", ", given.Keys.Select(Shown))}); it runs as it is on the list.");
        var declared = def.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (given.Keys.Where(k => !declared.Contains(k)).ToList() is { Count: > 0 } extra)
            return (null, $"it has no parameter {string.Join(", ", extra.Select(Shown))}; its parameters are {string.Join("; ", def.Params.Select(p => p.Shown))}.");
        if (def.Params.Where(p => !given.ContainsKey(p.Name)).ToList() is { Count: > 0 } missing)
            return (null, $"no value was given for {string.Join("; ", missing.Select(p => p.Shown))}: give values {{name: value}} for each of its parameters.");

        var passed = new List<(string, string)>();
        foreach (var p in def.Params)
        {
            var (value, refusal) = p.Kind switch
            {
                ParamKinds.Int => CheckInt(p, given[p.Name]),
                ParamKinds.Choice => CheckChoice(p, given[p.Name]),
                ParamKinds.Names => CheckNames(p, given[p.Name]),
                ParamKinds.Commit => await CheckCommitAsync(p, given[p.Name], git, def.Repo, team, ct),
                _ => (null, $"the parameter {p.Name} has an unknown kind."),
            };
            if (refusal is not null) return (null, refusal);
            passed.Add((p.Name, value!));
        }
        var byName = passed.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        var args = new List<string>(def.Args.Count);
        var indexOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < def.Args.Count; i++)
        {
            var a = def.Args[i];
            var p = def.Params.FirstOrDefault(x => x.Placeholder == a);
            if (p is not null)
            {
                args.Add(byName[p.Name]);
                indexOf[p.Name] = i;
                continue;
            }
            // A place inside a longer argument: each value goes in by its place, once, and the argument stays one argument. The
            // values are checked and are one word each; a value is never read for another place (text is replaced in one pass).
            var inside = false;
            foreach (var q in def.Params)
            {
                if (HostTaskRules.CountOf(a, q.Placeholder) == 0) continue;
                indexOf[q.Name] = i;
                inside = true;
            }
            args.Add(inside ? FillInside(a, def.Params, byName) : a);
        }
        if (def.Params.FirstOrDefault(p => !indexOf.ContainsKey(p.Name)) is { } unplaced)
            return (null, $"the parameter {unplaced.Name} has no place in the arguments.");
        return (new ParamFill(args, passed, [.. def.Params.Select(p => indexOf[p.Name])]), null);
    }

    /// <summary>An argument with the places of the parameters it holds replaced by their values, in one pass over the argument's own text.</summary>
    private static string FillInside(string argument, IReadOnlyList<TaskParam> parameters, IReadOnlyDictionary<string, string> values)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < argument.Length;)
        {
            var hit = parameters.FirstOrDefault(p => string.CompareOrdinal(argument, i, p.Placeholder, 0, p.Placeholder.Length) == 0);
            if (hit is null) { sb.Append(argument[i++]); continue; }
            sb.Append(values[hit.Name]);
            i += hit.Placeholder.Length;
        }
        return sb.ToString();
    }

    private static (string?, string?) CheckInt(TaskParam p, string v)
    {
        var digits = v.StartsWith('-') || v.StartsWith('+') ? v[1..] : v;
        if (digits.Length == 0 || digits.Length > 19 || !digits.All(char.IsAsciiDigit)
            || !long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < p.Min || n > p.Max)
            return (null, $"{Shown(v)} for {p.Name} is not {p.Accepts}.");
        return (n.ToString(CultureInfo.InvariantCulture), null);
    }

    /// <summary>
    /// Test names: one or more joined by '|', each of letters, digits, '_' and '.' and starting with a letter; at most the
    /// parameter's max names and 4000 characters. The refusal says which name broke which rule. The value is one argument.
    /// </summary>
    private static (string?, string?) CheckNames(TaskParam p, string v)
    {
        string Bad(string why) => $"{Shown(v)} for {p.Name} is not {p.Accepts}: {why}.";
        if (v.Length == 0) return (null, Bad("it is empty"));
        if (v.Length > ParamKinds.MaxNamesLength) return (null, Bad($"it is {v.Length} characters, more than {ParamKinds.MaxNamesLength}"));
        var names = v.Split('|');
        if (names.Length > p.MaxNames) return (null, Bad($"it has {names.Length} names, more than {p.MaxNames}"));
        for (var i = 0; i < names.Length; i++)
        {
            var n = names[i];
            var at = $"name {i + 1} {Dq(n)}";
            if (n.Length == 0) return (null, Bad($"name {i + 1} is empty"));
            if (!char.IsAsciiLetter(n[0])) return (null, Bad($"{at}: it must start with a letter"));
            foreach (var c in n)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.'))
                    return (null, Bad($"{at}: {Dq(c.ToString())} is not allowed (letters, digits, _ and . only)"));
        }
        return (v, null);
    }

    private static string Dq(string v) => "\"" + Shown(v)[1..^1] + "\"";

    private static (string?, string?) CheckChoice(TaskParam p, string v) =>
        p.Choices.Contains(v, StringComparer.Ordinal) ? (v, null) : (null, $"{Shown(v)} for {p.Name} is not one of its choices ({string.Join(", ", p.Choices)}).");

    /// <summary>
    /// A commit: a hex sha of 7 to 40 characters, or the team's branch team/&lt;team&gt;, a member branch
    /// members/&lt;team&gt;/&lt;name&gt; or a tag. Never starting with '-', and no "..", ':', whitespace, control characters
    /// or other revision syntax. It must resolve to a commit in the task's own repository; the full sha is passed.
    /// </summary>
    private static async Task<(string?, string?)> CheckCommitAsync(TaskParam p, string v, RepoGit? git, string repo, string? team, CancellationToken ct)
    {
        var bad = (null as string, $"{Shown(v)} for {p.Name} is not a commit: give a sha of 7 to 40 hex characters, or a branch or tag of the team"
            + (team is null ? "" : $" ({TeamRepos.TeamBranchFor(team)}, {TeamRepos.MemberBranchPrefix(team)}<name> or a tag)") + ".");
        if (CommitReference(v, team) is not { } reference) return bad;
        if (git is null) return (null, $"{Shown(v)} for {p.Name} cannot be checked: the task runs in no repository.");
        if (await ResolveAsync(git, reference, ct) is not { } sha)
            return (null, HexSha().IsMatch(v) || reference != v
                ? $"{Shown(v)} for {p.Name} is not a commit of the repository {repo}: no such commit, branch or tag there (a commit of another repository does not count)."
                : $"{Shown(v)} for {p.Name} is not a branch of the repository {repo}.");
        return (sha, null);
    }

    /// <summary>Whether a value is a hex sha of 7 to 40 characters (any letter case).</summary>
    public static bool IsHexSha(string v) => HexSha().IsMatch(v);

    /// <summary>
    /// The git reference a commit value names, or null when it cannot be one: a hex sha of 7 to 40 characters as it is, the
    /// team's branch team/&lt;team&gt; or a member branch members/&lt;team&gt;/&lt;name&gt; as it is, anything else only as a tag
    /// (refs/tags/...). Never starting with '-', and no "..", ':', whitespace, control characters or other revision syntax.
    /// </summary>
    public static string? CommitReference(string v, string? team)
    {
        if (v.Length is 0 or > 200 || v.StartsWith('-') || v.Contains("..", StringComparison.Ordinal) || v.Contains("@{", StringComparison.Ordinal)
            || v.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is ':' or '^' or '~' or '?' or '*' or '[' or '\\')
            || v.StartsWith('/') || v.EndsWith('/') || v.EndsWith(".lock", StringComparison.Ordinal) || v == "@")
            return null;
        if (HexSha().IsMatch(v)) return v;
        if (team is not null && (v == TeamRepos.TeamBranchFor(team)
                 || (v.StartsWith(TeamRepos.MemberBranchPrefix(team), StringComparison.Ordinal) && v.Length > TeamRepos.MemberBranchPrefix(team).Length)))
            return v;
        return "refs/tags/" + v; // anything else is the name of a tag, and only a tag
    }

    /// <summary>The full sha a commit value resolves to in this repository (<see cref="CommitReference"/>), or null: not a commit of it.</summary>
    public static async Task<string?> ResolveCommitAsync(RepoGit git, string v, string? team, CancellationToken ct) =>
        CommitReference(v, team) is { } reference ? await ResolveAsync(git, reference, ct) : null;

    private static async Task<string?> ResolveAsync(RepoGit git, string reference, CancellationToken ct)
    {
        var r = await git.TryAsync(ct, "rev-parse", "--verify", "--end-of-options", reference + "^{commit}");
        var sha = r.Stdout.Trim();
        return r.ExitCode == 0 && FullSha().IsMatch(sha) ? sha : null;
    }

    /// <summary>A value as a refusal repeats it: quoted, cut, its control characters shown as '?'.</summary>
    public static string Shown(string v)
    {
        var clean = new string([.. v.Select(c => char.IsControl(c) ? '?' : c)]);
        return "'" + (clean.Length > ShownValueLength ? clean[..ShownValueLength] + "â€¦" : clean) + "'";
    }
}
