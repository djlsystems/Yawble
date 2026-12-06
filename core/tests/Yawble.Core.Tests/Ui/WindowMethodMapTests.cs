using System.Text.RegularExpressions;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// The window's method map (shell/src/shared/methods.ts) lists every core method a window's page may call; Electron
/// main lets a page reach exactly those names. Each name must be a method the core handles: a name the core does not
/// know is a call that can only fail, and an entry on the allow list for nothing. The core's handlers are read from
/// their sources (a switch arm, a case, a comparison, a named constant or a route added to a route table), as the map is.
/// </summary>
public class WindowMethodMapTests
{
    [Fact]
    public void EveryMethodInTheWindowsMap_IsOneTheCoreHandles()
    {
        var map = MapNames();
        Assert.True(map.Count > 250, $"only {map.Count} names read from the window's method map");
        Assert.Contains("teams.create", map);
        Assert.Contains("terminal.attach", map);

        var handled = HandledMethods();
        Assert.True(handled.Count > 250, $"only {handled.Count} methods found in the core's handlers");
        var unknown = map.Where(m => !handled.Contains(m)).Order(StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "in the window's method map but not handled by the core: " + string.Join(", ", unknown));
    }

    /// <summary>The terminal window's own list names only methods of the map.</summary>
    [Fact]
    public void TheTerminalWindowsList_IsPartOfTheMap()
    {
        var text = File.ReadAllText(MapFile());
        var list = Regex.Match(text, @"TERMINAL_WINDOW_METHODS = \[(.*?)\]", RegexOptions.Singleline);
        Assert.True(list.Success, "TERMINAL_WINDOW_METHODS was not found in the window's method map");
        var names = Regex.Matches(list.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(names);
        var map = MapNames();
        Assert.All(names, n => Assert.Contains(n, map));
        Assert.All(names, n => Assert.StartsWith("terminal.", n, StringComparison.Ordinal));
    }

    /// <summary>
    /// Every entry spells out its shapes: no <c>Loose</c> params, and no <c>any</c> or <c>unknown</c> in its result unless
    /// the entry's line says why with a <c>// free-form: reason</c> comment.
    /// </summary>
    [Fact]
    public void EveryEntryInTheWindowsMap_HasExactTypes()
    {
        var entries = MapEntries(File.ReadAllText(MapFile()));
        Assert.True(entries.Count > 250, $"only {entries.Count} entries read from the window's method map");
        Assert.Equal(MapNames().Order(StringComparer.Ordinal), entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        var loose = entries.Select(TypeProblem).OfType<string>().ToList();
        Assert.True(loose.Count == 0, "entries without exact types:\n" + string.Join("\n", loose));
    }

    [Theory]
    [InlineData("  'a.b': m<{ id: number }, Thing>(),", null)]
    [InlineData("  'a.b': m<None, { ok: true }>(),", null)]
    [InlineData("  'a.b': m<{ values?: Record<string, unknown> }, Thing>(),", null)]
    [InlineData("  'a.b': m<{ f: (x: number) => string }, Map<string, number[]>>(),", null)]
    [InlineData("  'a.b': m<None, Company | Anywhere | UnknownKey>(),", null)]
    [InlineData("  'a.b': m<None, any>(), // free-form: the caller's own JSON, stored and given back as it was", null)]
    [InlineData("  'a.b': m<Loose, Thing>(),", "Loose params")]
    [InlineData("  'a.b': m<Loose & { id: number }, Thing>(),", "Loose params")]
    [InlineData("  'a.b': m<{ id: number }, any>(),", "any or unknown")]
    [InlineData("  'a.b': m<{ id: number }, unknown>(),", "any or unknown")]
    [InlineData("  'a.b': m<{ id: number }, Record<string, any>>(),", "any or unknown")]
    [InlineData("  'a.b': m<{ id: number }, { rows: unknown[] }>(),", "any or unknown")]
    [InlineData("  'a.b': m<None, any>(), // the caller's own", "any or unknown")]
    [InlineData("  'a.b': m<None, any>(), // free-form:", "any or unknown")]
    [InlineData("  'a.b': m<None, any>(), // free-form:   ", "any or unknown")]
    [InlineData("  'a.b': m<Loose, any>(), // free-form: says why, but the params are still loose", "Loose params")]
    public void TheExactTypesCheck_ReadsAnEntryLine(string line, string? problem)
    {
        var entry = Assert.Single(MapEntries("export const CORE_METHODS = {\n" + line + "\n} as const;\n"));
        Assert.Equal("a.b", entry.Name);
        var found = TypeProblem(entry);
        if (problem is null) Assert.Null(found);
        else Assert.Contains(problem, found ?? "(no problem found)", StringComparison.Ordinal);
    }

    /// <summary>An entry line that does not read as <c>'name': m&lt;Params, Result&gt;(),</c> fails rather than passing unchecked.</summary>
    [Fact]
    public void TheExactTypesCheck_RefusesAnEntryItCannotRead()
    {
        Assert.Throws<InvalidOperationException>(() => MapEntries("export const CORE_METHODS = {\n  'a.b': m<Loose,\n    Thing>(),\n} as const;\n"));
        Assert.Throws<InvalidOperationException>(() => MapEntries("export const CORE_METHODS = {\n  'a.b': m<OnlyOne>(),\n} as const;\n"));
        Assert.Throws<InvalidOperationException>(() => MapEntries("const OTHER = {};\n"));
    }

    private sealed record MapEntry(string Name, string Params, string Result, string? Comment, string Line);

    private static string? TypeProblem(MapEntry e)
    {
        if (Regex.IsMatch(e.Params, @"\bLoose\b")) return $"{e.Name}: Loose params, write the shape the core's handler reads ({e.Line.Trim()})";
        if (!Regex.IsMatch(e.Result, @"\b(?:any|unknown)\b")) return null;
        var why = e.Comment is null ? null : Regex.Match(e.Comment, @"^//\s*free-form:\s*(\S.*)$");
        return why is { Success: true } ? null
            : $"{e.Name}: any or unknown in the result without a '// free-form: why' comment on its line ({e.Line.Trim()})";
    }

    /// <summary>
    /// The entries of CORE_METHODS, one a line: <c>'name': m&lt;Params, Result&gt;(),</c> and an optional trailing
    /// comment. Params and Result are split at the comma outside any brackets.
    /// </summary>
    private static List<MapEntry> MapEntries(string text)
    {
        var body = Regex.Match(text, @"^export const CORE_METHODS = \{\r?\n(.*?)^\} as const;", RegexOptions.Singleline | RegexOptions.Multiline);
        if (!body.Success) throw new InvalidOperationException("CORE_METHODS was not found in the window's method map");
        var entries = new List<MapEntry>();
        foreach (var raw in body.Groups[1].Value.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var start = Regex.Match(line, @"^\s*'([a-z][A-Za-z]*(?:\.[A-Za-z]+)+)': m<");
            if (!start.Success)
            {
                var t = line.TrimStart();
                if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("/*", StringComparison.Ordinal) || t.StartsWith('*')) continue;
                throw new InvalidOperationException("a line of CORE_METHODS that is not one whole entry: " + line.Trim());
            }
            var generics = Generics(line, start.Index + start.Length)
                ?? throw new InvalidOperationException("an entry whose m<Params, Result>() is not on its one line: " + line.Trim());
            var rest = line[(generics.End + 1)..];
            var tail = Regex.Match(rest, @"^\(\),\s*(//.*)?$");
            if (!tail.Success) throw new InvalidOperationException("an entry that does not end in (), and an optional comment: " + line.Trim());
            var parts = SplitTopLevel(generics.Inner);
            if (parts.Count != 2) throw new InvalidOperationException("an entry without exactly a params and a result type: " + line.Trim());
            entries.Add(new MapEntry(start.Groups[1].Value, parts[0].Trim(), parts[1].Trim(),
                tail.Groups[1].Success ? tail.Groups[1].Value.Trim() : null, line));
        }
        return entries;
    }

    /// <summary>The text between m&lt; (just before <paramref name="from"/>) and its closing &gt;, and that &gt;'s index; null if the line ends first.</summary>
    private static (string Inner, int End)? Generics(string line, int from)
    {
        var depth = 1;
        for (var i = from; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '=' && i + 1 < line.Length && line[i + 1] == '>') { i++; continue; } // an arrow, not a bracket
            if (c is '<' or '{' or '(' or '[') depth++;
            else if (c is '>' or '}' or ')' or ']') depth--;
            if (depth == 0) return c == '>' ? (line[from..i], i) : null;
        }
        return null;
    }

    private static List<string> SplitTopLevel(string inner)
    {
        var parts = new List<string>();
        var depth = 0;
        var last = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c == '=' && i + 1 < inner.Length && inner[i + 1] == '>') { i++; continue; }
            if (c is '<' or '{' or '(' or '[') depth++;
            else if (c is '>' or '}' or ')' or ']') depth--;
            else if (c == ',' && depth == 0) { parts.Add(inner[last..i]); last = i + 1; }
        }
        parts.Add(inner[last..]);
        return parts;
    }

    private static string MapFile() => Path.Combine(RepoRoot(), "shell", "src", "shared", "methods.ts");

    /// <summary>The names in CORE_METHODS: one entry a line, <c>'name': m&lt;Params, Result&gt;(),</c>.</summary>
    private static HashSet<string> MapNames() =>
        [.. Regex.Matches(File.ReadAllText(MapFile()), @"^\s*'([a-z][A-Za-z]*(?:\.[A-Za-z]+)+)': m<", RegexOptions.Multiline).Select(m => m.Groups[1].Value)];

    /// <summary>
    /// Every method name in a handler's position in the core's sources: a switch arm or a case (also one of several
    /// joined by "or"), a comparison with the method, a named constant, and a route added to a route table.
    /// </summary>
    private static HashSet<string> HandledMethods()
    {
        var src = Path.Combine(RepoRoot(), "core", "src");
        const string name = """
            "([a-z][A-Za-z]*(?:\.[A-Za-z]+)+)"
            """;
        var n = name.Trim();
        Regex[] patterns =
        [
            new($"""(?:case |^\s*|\bor |\bis ){n}(?=(?:\s+or\s+"[^"]+")*\s*(?:=>|:|when\b|or\b|;|\)))""", RegexOptions.Multiline),
            new($"""\bmethod\s*(?:==|is)\s*{n}"""),
            new($"""\bconst string \w+ = {n};"""),
            new($"""\broutes\.(?:Read|Change|ReadOrSet)\(\s*{n}"""),
        ];
        var methods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            var text = File.ReadAllText(file);
            foreach (var pattern in patterns)
                foreach (Match m in pattern.Matches(text)) methods.Add(m.Groups[1].Value);
        }
        return methods;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "core", "src", "Yawble.Core", "Ipc", "RpcDispatcher.cs"))) return dir.FullName;
        throw new InvalidOperationException("the repository's sources were not found above " + AppContext.BaseDirectory);
    }
}
