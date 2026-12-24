using System.Text.Json.Nodes;
using Yawble.Core.Agents.Profiles;

namespace Yawble.Core.Teams;

/// <summary>One thing a team needs that this computer does not have, with the plain fix.</summary>
/// <param name="Kind">One of <see cref="TeamDependencyCheck.Kinds"/>.</param>
/// <param name="Name">What is missing: the program entry's name, the repository, the CLI, the model, the toolchain, the Connection or the binding.</param>
/// <param name="Fix">What the person does about it, in their words ("install Node.js 20 or newer").</param>
public sealed record DependencyMissing(string Kind, string Name, string Fix)
{
    /// <summary>For a Connection: the key of the file's entry that describes it (<see cref="TeamLinkMatch.LinkKeyFor"/>); null when none does or more than one could.</summary>
    public string? LinkKey { get; init; }

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["kind"] = Kind, ["name"] = Name, ["fix"] = Fix };
        if (LinkKey is not null) json["linkKey"] = LinkKey;
        return json;
    }
}

/// <summary>The answer of a dependency check: ready when nothing is missing.</summary>
public sealed record DependencyResult(IReadOnlyList<DependencyMissing> Missing)
{
    public bool Ready => Missing.Count == 0;

    /// <summary>The previews' <c>dependencies</c> field: <c>{ready, missing: [{kind, name, fix}]}</c>.</summary>
    public JsonObject ToJson() => new()
    {
        ["ready"] = Ready,
        ["missing"] = new JsonArray([.. Missing.Select(m => (JsonNode)m.ToJson())]),
    };
}

/// <summary>
/// What the destination of a move or an import is missing for a team's <see cref="TeamNeeds"/>, asked of an
/// <see cref="IDependencyProbe"/>: each program resolves (a name on the PATH, or a full path) and its repository or
/// folder will exist after the import; each member's agent CLI is installed and signed in and its model is known;
/// each toolchain a program needs is present at its minimum version; each Connection exists here or is carried
/// sealed; each bound folder can be mapped. A toolchain is asked about only when a program needs it.
/// </summary>
public static class TeamDependencyCheck
{
    public const string Program = "program", Repo = "repo", Folder = "folder", Cli = "cli", SignIn = "signIn", Model = "model",
        Toolchain = "toolchain", Connection = "connection", Binding = "binding";

    /// <summary>Every kind a missing item can have.</summary>
    public static IReadOnlyList<string> Kinds { get; } = [Program, Repo, Folder, Toolchain, Cli, SignIn, Model, Connection, Binding];

    /// <summary>Checks <paramref name="needs"/> here.</summary>
    /// <param name="needs">What the team needs (the package's manifest <c>needs</c>).</param>
    /// <param name="probe">What is on this computer.</param>
    /// <param name="teamId">The team on this computer the Connections are asked for (0 before the team exists here).</param>
    /// <param name="repos">The repositories the team will have after the import (carried and already here); null: not checked.</param>
    /// <param name="folders">The folders the team will have after the import, by the name a program gives; null: only the probe's mapping counts.</param>
    /// <param name="modelKnown">Whether a CLI knows a model (cli, model); null: the probe's <see cref="IDependencyProbe.ModelKnown"/>.</param>
    public static DependencyResult Run(TeamNeeds needs, IDependencyProbe probe, long teamId = 0, IReadOnlyCollection<string>? repos = null,
        IReadOnlyCollection<string>? folders = null, Func<string, string, bool>? modelKnown = null)
    {
        var missing = new List<DependencyMissing>();
        var seen = new HashSet<(string, string)>();
        void Add(string kind, string name, string fix)
        {
            if (seen.Add((kind, name.ToLowerInvariant()))) missing.Add(new DependencyMissing(kind, name, fix));
        }

        foreach (var p in needs.Programs)
        {
            var name = p.Name.Length > 0 ? p.Name : p.Program;
            var program = p.Program.Trim();
            var byName = program.Length > 0 && !program.Contains('/') && !program.Contains('\\');
            // A path inside the repository or folder is checked when the run is evaluated there; the repository or folder is checked here.
            if ((byName || Path.IsPathFullyQualified(program)) && probe.ResolveProgram(program) is null)
                Add(Program, name, byName
                    ? $"install {program} or put it on this computer's PATH, or give the program's full path"
                    : $"install the program at {program}, or change the entry to where it is on this computer");
            if (!string.IsNullOrWhiteSpace(p.Repo) && repos is not null && !repos.Contains(p.Repo, StringComparer.OrdinalIgnoreCase))
                Add(Repo, p.Repo, $"add the repository {p.Repo} to the team, or change {name} to run in one it has");
            if (!string.IsNullOrWhiteSpace(p.Folder) && !(folders?.Contains(p.Folder, StringComparer.OrdinalIgnoreCase) ?? false) && !probe.FolderMappable(teamId, p.Folder))
                Add(Folder, p.Folder, $"map the folder {p.Folder} to a folder on this computer, or change {name} to run in one that exists");
        }

        // Each toolchain once, at the highest minimum any program states.
        var toolchains = needs.Programs.SelectMany(p => p.Toolchains).Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name.Trim().ToLowerInvariant())
            .Select(g => (Name: g.Key, Min: g.Select(t => t.MinVersion).Where(v => !string.IsNullOrWhiteSpace(v))
                .Aggregate((string?)null, (a, b) => a is null || !Toolchains.AtLeast(a, b) ? b : a)));
        foreach (var (name, min) in toolchains)
        {
            var version = probe.Toolchain(name);
            if (version is null || !Toolchains.AtLeast(version, min))
                Add(Toolchain, name, version is null ? Toolchains.Fix(name, min) : $"{name} {version} is older than {min}: {Toolchains.Fix(name, min)}");
        }

        foreach (var cli in AgentsToCheck(needs, probe))
        {
            string[] names = [.. cli.Select(a => a.Member).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
            var forWhom = names.Length > 0 ? $" ({string.Join(", ", names)} {(cli.Count() == 1 ? "uses" : "use")} it)" : "";
            // An agent that is not offered is never installed or signed in to: who uses it, and the notice, whether or not it is on this computer.
            if (probe.Agents.NotOfferedUse(cli.Key, names) is { } hidden)
            {
                Add(Cli, hidden.Name, hidden.Text);
                continue;
            }
            if (!probe.CliInstalled(cli.Key))
            {
                Add(Cli, cli.Key, $"install the {cli.Key} CLI{forWhom}");
                continue;
            }
            if (!probe.CliSignedIn(cli.Key))
                Add(SignIn, cli.Key, (probe.CliSignInUnusable(cli.Key)?.TrimEnd('.') ?? $"sign in to the {cli.Key} CLI") + forWhom);
            modelKnown ??= probe.ModelKnown;
            foreach (var model in cli.Select(a => a.Model?.Trim()).Where(m => !string.IsNullOrEmpty(m)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!modelKnown(cli.Key, model!))
                    Add(Model, model!, $"the {cli.Key} CLI here does not offer the model {model}: update the CLI, or pick another model for the members who use it");
        }

        foreach (var c in needs.Connections.Where(c => !c.CarriedSealed))
        {
            var name = c.Name.Length > 0 ? c.Name : c.Id;
            if (!probe.ConnectionExists(teamId, name))
                Add(Connection, name, $"add the Connection {name} on this computer, or include secrets in the export so it is carried sealed");
        }

        foreach (var f in needs.Folders.Where(f => !string.IsNullOrWhiteSpace(f.Binding)))
            if (!(folders?.Contains(f.Binding, StringComparer.OrdinalIgnoreCase) ?? false) && !probe.FolderMappable(teamId, f.Binding))
                Add(Binding, f.Binding, f.SourcePath.Length > 0
                    ? $"map the folder {f.Binding} (it was {f.SourcePath}) to a folder on this computer"
                    : $"map the folder {f.Binding} to a folder on this computer");

        return new DependencyResult(missing);
    }

    /// <summary>
    /// The team's agents by what is checked here: the CLI's id (members on a custom agent of this computer are with those on its
    /// base), but an agent that is not offered, a custom one based on it too, by its own name. A name not known here stays as written.
    /// </summary>
    internal static IEnumerable<IGrouping<string, TeamAgentNeed>> AgentsToCheck(TeamNeeds needs, IDependencyProbe probe) =>
        needs.Agents.Where(a => !string.IsNullOrWhiteSpace(a.Cli))
            .GroupBy(a => probe.Agents.RunsOfferedCli(a.Cli) ? probe.Agents.CliIdOf(a.Cli) : a.Cli.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The refusal code of an import or move start while something is missing and goAheadAnyway is not set.</summary>
    public const string MissingCode = "dependencies_missing";

    /// <summary>The refusal text of <see cref="MissingCode"/>: what is missing, by name.</summary>
    public static string MissingText(DependencyResult result) =>
        $"This computer is missing what the team needs ({result.Missing.Count}: {string.Join(", ", result.Missing.Select(m => m.Name))}). Fix it and check again, or go ahead anyway.";

    /// <summary>
    /// The check for a team arriving here from a package (a file import or a move), before it exists here: its
    /// repositories are the ones the package carries (the team's own as "main", as a program names it), and its folders
    /// the ones <paramref name="folderFor"/> maps (null: a folder that exists here at the same path, as the import maps it).
    /// </summary>
    public static DependencyResult ForArrival(TeamNeeds needs, IDependencyProbe probe, IEnumerable<PackageRepoInfo> repos, Func<string, string?>? folderFor = null) =>
        Run(needs, probe, 0, RepoNamesAfterImport(repos), FoldersAfterImport(needs, folderFor));

    /// <summary>The repository names a program can give after the import: "main" for the team's own, an added one by its name.</summary>
    public static IReadOnlyList<string> RepoNamesAfterImport(IEnumerable<PackageRepoInfo> repos) =>
        [.. repos.Select(r => r.Role == "team" ? "main" : r.Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static IReadOnlyList<string> FoldersAfterImport(TeamNeeds needs, Func<string, string?>? folderFor)
    {
        folderFor ??= b => Path.IsPathFullyQualified(b) && Directory.Exists(b) ? b : null;
        return [.. needs.Folders.Select(f => f.Binding).Concat(needs.Programs.Select(p => p.Folder ?? ""))
            .Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(b => !string.IsNullOrWhiteSpace(folderFor(b)))];
    }
}
