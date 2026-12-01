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
