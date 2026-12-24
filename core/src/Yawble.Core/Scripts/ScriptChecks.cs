using Acornima;
using Yawble.Core.Storage;

namespace Yawble.Core.Scripts;

/// <summary>
/// What a Save refuses: a script.json that does not read, a main file that is not there, a JavaScript file that does
/// not parse, and for a team an integration (a web API or a mailbox) the team does not have. Each problem names its
/// file, and its line when known.
/// </summary>
public static class ScriptChecks
{
    /// <summary>Checks a script's files in <paramref name="folder"/> by themselves: what is wrong for every team, and for none.</summary>
    public static IReadOnlyList<ScriptProblem> Check(string folder) => Check(folder, null, null);

    /// <summary>
    /// Checks a script's files in <paramref name="folder"/> (a folder of its files, without .git), and with a team that
    /// the team has every integration script.json names.
    /// </summary>
    public static IReadOnlyList<ScriptProblem> Check(string folder, string? team, Func<string, bool>? teamHasIntegration)
    {
        var problems = new List<ScriptProblem>();
        var manifestPath = Path.Combine(folder, ScriptManifest.File);
        ScriptManifest? manifest = null;
        if (!File.Exists(manifestPath)) problems.Add(new ScriptProblem("the script has no script.json", ScriptManifest.File));
        else
        {
            try { manifest = ScriptManifest.Parse(File.ReadAllText(manifestPath)); }
            catch (ScriptProblem p) { problems.Add(p); }
        }
        if (manifest is not null)
        {
            if (!File.Exists(Path.Combine(folder, manifest.Main.Replace('/', Path.DirectorySeparatorChar))))
                problems.Add(new ScriptProblem($"the main file {manifest.Main} is not there", ScriptManifest.File));
            foreach (var name in manifest.Integrations)
                if (teamHasIntegration is not null && !teamHasIntegration(name))
                    problems.Add(new ScriptProblem($"{team} has no integration '{name}'", ScriptManifest.File));
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var relative = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || relative.Contains("/node_modules/") || relative.StartsWith("node_modules/")) continue;
            if (!relative.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && !relative.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)) continue;
            if (SyntaxError(File.ReadAllText(file)) is { } error)
                problems.Add(new ScriptProblem($"{relative}:{error.Line} {error.Message}", relative, error.Line));
        }
        return problems;
    }

    /// <summary>
    /// Whether an integration of that name exists for a script to call: a web API or website ("name" or "api:name") or
    /// a mailbox ("name" or "email:name"), any case.
    /// </summary>
    public static bool IntegrationExists(string connectionString, string name)
    {
        var n = (name ?? "").Trim();
        var api = !n.StartsWith("email:", StringComparison.OrdinalIgnoreCase);
        var mailbox = !n.StartsWith("api:", StringComparison.OrdinalIgnoreCase);
        if (!api) n = n[6..].Trim();
        else if (!mailbox) n = n[4..].Trim();
        if (n.Length == 0) return false;
        using var c = Storage.Db.Open(connectionString);
        return c.ScalarLong(
            "SELECT (SELECT COUNT(*) FROM apis WHERE $api AND name = $n COLLATE NOCASE) + (SELECT COUNT(*) FROM email_integrations WHERE $mailbox AND name = $n COLLATE NOCASE);",
            ("$n", n), ("$api", api ? 1 : 0), ("$mailbox", mailbox ? 1 : 0)) > 0;
    }

    /// <summary>
    /// <see cref="IntegrationExists(string, string)"/> as the scripts of <paramref name="team"/> (by its name) read the name: a name a team
    /// move changed is there while its entry is, and not once that was removed, whatever else has the name.
    /// </summary>
    public static bool IntegrationExists(string connectionString, string team, string name)
    {
        long? teamId;
        using (var c = Storage.Db.Open(connectionString))
            teamId = c.Query("SELECT id, name FROM teams;", r => (Id: r.GetInt64(0), Name: r.GetString(1)))
                .Where(t => Bus.TeamNames.Same(t.Name, team)).Select(t => (long?)t.Id).FirstOrDefault();
        if (teamId is not { } id) return IntegrationExists(connectionString, name);
        var read = Integrations.IntegrationService.ScriptNameFor(connectionString, id, name);
        return !read.Removed && IntegrationExists(connectionString, read.Name);
    }

    /// <summary>Every integration a script may name, by name: the web APIs and websites (kind "api") and the mailboxes (kind "email").</summary>
    public static IReadOnlyList<(string Name, string Kind)> IntegrationNames(string connectionString)
    {
        var all = new List<(string, string)>();
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name, 'api' FROM apis UNION ALL SELECT name, 'email' FROM email_integrations ORDER BY 1 COLLATE NOCASE;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) all.Add((r.GetString(0), r.GetString(1)));
        return all;
    }

    /// <summary>The first syntax error of a JavaScript module's text (line from 1); null when it parses.</summary>
    public static (string Message, int Line)? SyntaxError(string source)
    {
        try
        {
            new Parser(new ParserOptions { AllowReturnOutsideFunction = false }).ParseModule(source);
            return null;
        }
        catch (ParseErrorException e)
        {
            return (e.Description, Math.Max(1, e.LineNumber));
        }
    }
}
