using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Teams;

namespace Yawble.Core.Tasks;

/// <summary>The host's git on one repository, hardened for reading a checkout the person (not an agent) owns.</summary>
public sealed class RepoGit(HostGit git, string path)
{
    public string Path { get; } = path;

    // No filesystem monitor and no optional lock: a repository config must not make a read-only check run a program.
    private static readonly string[] Hardening = ["-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "--no-optional-locks"];

    public Task<GitResult> TryAsync(CancellationToken ct, params string[] args) => git.TryRunAsync(Path, [.. Hardening, .. args], ct);

    public async Task<string?> RevAsync(string reference, CancellationToken ct)
    {
        var r = await TryAsync(ct, "rev-parse", "--verify", "-q", reference + "^{commit}");
        return r.ExitCode == 0 && r.Stdout.Length > 0 ? r.Stdout : null;
    }

    /// <summary>
    /// What the checkout holds that its commit does not: git's short status lines, empty when it is clean. Files that
    /// differ from the commit only in their line endings are not changes: the person's git writes a text file with the
    /// line endings of their system (core.autocrlf on Windows), which this git, run without the person's config, reads
    /// as an edit of every line. A staged, deleted, added or untracked file is always a change.
    /// </summary>
    public async Task<GitResult> ChangesAsync(CancellationToken ct)
    {
        var status = await TryAsync(ct, "status", "--porcelain", "--untracked-files=normal", "--ignore-submodules=none");
        if (status.ExitCode != 0 || status.Stdout.Length == 0) return status;
        // Format 2 starts every line with its kind, so no line loses a leading blank: "1 .M" is a tracked file with
        // unstaged changes to its content and nothing staged.
        var precise = await TryAsync(ct, "status", "--porcelain=v2", "--untracked-files=normal", "--ignore-submodules=none");
        if (precise.ExitCode != 0 || precise.Stdout.Length == 0) return status;
        if (!precise.Stdout.Split('\n').All(l => l.StartsWith("1 .M ", StringComparison.Ordinal))) return status;
        var edits = await TryAsync(ct, "diff", "--ignore-cr-at-eol", "--quiet");
        return edits.ExitCode == 0 ? status with { Stdout = "" } : status;
    }
}

/// <summary>The tracked files at one commit: path to git blob id (the content identity of a file at that commit).</summary>
public sealed class TrackedTree(string commit, IReadOnlyDictionary<string, string> files)
{
    public string Commit { get; } = commit;
    public IReadOnlyDictionary<string, string> Files { get; } = files;
    public bool Has(string path) => Files.ContainsKey(path);
    public bool HasDirectory(string dir) => dir.Length == 0 || dir == "." || Files.Keys.Any(k => k.StartsWith(dir.TrimEnd('/') + "/", PathComparison));

    public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static async Task<TrackedTree> ReadAsync(RepoGit repo, string commit, CancellationToken ct)
    {
        var r = await repo.TryAsync(ct, "ls-tree", "-r", "-z", commit);
        if (r.ExitCode != 0) throw new GitException($"git ls-tree {commit} failed: {r.Stderr}");
        var files = new Dictionary<string, string>(PathComparer);
        foreach (var entry in r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) continue;
            var meta = entry[..tab].Split(' ');
            if (meta.Length < 3) continue;
            files[entry[(tab + 1)..]] = meta[2];
        }
        return new TrackedTree(commit, files);
    }
}

/// <summary>Which files "Always" will pin, and what the pin cannot cover.</summary>
public sealed record PinSet(IReadOnlyList<(string Path, string Blob)> Files, IReadOnlyList<string> Warnings)
{
    /// <summary>Nothing pinned but the command line itself (needs the person's explicit tick in files mode).</summary>
    public bool CommandLineOnly => Files.Count == 0;
}

public static class TaskPinning
{
    public const int FormatVersion = 1;

    private static readonly string[] NodeLocks = ["package.json", "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lockb", "bun.lock", ".npmrc"];
    private static readonly HashSet<string> NodePrograms = new(StringComparer.OrdinalIgnoreCase) { "npm", "pnpm", "yarn", "npx", "bun" };
    private static readonly string[] DotnetProps = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config"];
    private static readonly string[] ProjectExts = [".sln", ".slnx", ".csproj", ".fsproj", ".vbproj"];

    // ------------------------------------------------------------------ the pinned file set

    /// <param name="workdir">Repo-relative, '/'-separated; "" for the root.</param>
    /// <param name="programRelative">The program's repo-relative path when it lives inside the repo, else null.</param>
    public static PinSet Compute(HostTaskDef def, string workdir, string? programRelative, TrackedTree tree)
    {
        var picked = new Dictionary<string, string>(TrackedTree.PathComparer);
        var warnings = new List<string>();
        void Add(string? p)
        {
            if (p is not null && tree.Files.TryGetValue(p, out var blob)) picked[Actual(tree, p)] = blob;
        }

        Add(programRelative);
        var resolvedArgs = def.Args.Select(a => Resolve(workdir, a)).ToList();
        foreach (var a in resolvedArgs) Add(a);

        var kind = Path.GetFileNameWithoutExtension(def.Program.Replace('\\', '/').Split('/')[^1]);
        if (NodePrograms.Contains(kind))
        {
            foreach (var dir in new[] { workdir, "" }.Distinct())
                foreach (var f in NodeLocks) Add(Join(dir, f));
        }
        else if (kind.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var projectDirs = new List<string>();
            var found = false;
            foreach (var a in resolvedArgs.Where(a => a is not null))
            {
                if (ProjectExts.Any(e => a!.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && tree.Has(a!))
                {
                    Add(a);
                    projectDirs.Add(Parent(a!));
                    found = true;
                }
                else if (tree.HasDirectory(a!) && !tree.Has(a!))
                {
                    foreach (var f in ProjectsIn(tree, a!)) { Add(f); found = true; }
                    projectDirs.Add(a!);
                }
            }
            if (!found)
                foreach (var f in ProjectsIn(tree, workdir)) Add(f);
            foreach (var start in projectDirs.Append(workdir).Distinct())
                for (var dir = start; ; dir = Parent(dir))
                {
                    foreach (var f in DotnetProps) Add(Join(dir, f));
                    if (dir.Length == 0) break;
                }
        }

        foreach (var pattern in def.Watch)
        {
            var matched = false;
            var rx = GlobToRegex(pattern.Replace('\\', '/').TrimStart('/'));
            foreach (var p in tree.Files.Keys.Where(k => rx.IsMatch(k))) { Add(p); matched = true; }
            if (!matched) warnings.Add($"watch '{pattern}' matches no tracked file at {Short(tree.Commit)}: it pins nothing");
        }
        if (programRelative is not null && !tree.Has(programRelative)) warnings.Add($"the program {programRelative} is not tracked at {Short(tree.Commit)}");
        return new PinSet(picked.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value)).ToList(), warnings);
    }

    private static string Actual(TrackedTree tree, string p) => tree.Files.Keys.First(k => string.Equals(k, p, TrackedTree.PathComparison));

    private static IEnumerable<string> ProjectsIn(TrackedTree tree, string dir) =>
        tree.Files.Keys.Where(k => Parent(k).Equals(dir, TrackedTree.PathComparison) && ProjectExts.Any(e => k.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    private static string Parent(string p) { var i = p.LastIndexOf('/'); return i < 0 ? "" : p[..i]; }
    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;

    /// <summary>An argument resolved against the working folder as a repo-relative path, or null when it leaves the repo or is not a path.</summary>
    internal static string? Resolve(string workdir, string arg)
    {
        if (arg.Length == 0 || arg.StartsWith('-') || Path.IsPathRooted(arg) || arg.Contains(':')) return null;
        var parts = new List<string>(workdir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var s in arg.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (s == ".") continue;
            if (s == "..") { if (parts.Count == 0) return null; parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(s);
        }
        return string.Join('/', parts);
    }

    public static Regex GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var ch = glob[i];
            if (ch == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                else sb.Append(".*");
            }
            else if (ch == '*') sb.Append("[^/]*");
            else if (ch == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(ch.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
    }

    // ------------------------------------------------------------------ hashes

    /// <summary>The canonical definition (fixed key order) and its SHA-256. The name is not in it; the resolved program path is.</summary>
    public static (string Json, string Hash) Definition(long teamId, HostTaskDef d, string resolvedProgram)
    {
        var program = OperatingSystem.IsWindows() ? resolvedProgram.ToLowerInvariant() : resolvedProgram;
        var node = new JsonObject
        {
            ["version"] = FormatVersion,
            ["team"] = teamId,
            ["repo"] = d.Repo,
            ["program"] = program,
            ["args"] = new JsonArray(d.Args.Select(a => (JsonNode?)a).ToArray()),
            ["workdir"] = d.Workdir,
            ["timeout_s"] = d.TimeoutSeconds,
            ["env_names"] = new JsonArray(d.EnvNames.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x).ToArray()),
            ["watch"] = new JsonArray(d.Watch.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x).ToArray()),
            ["pin_mode"] = d.PinMode,
        };
        // Absent when there are no bindings, so a task saved before bindings existed keeps the hash it was approved at.
        if (SecretPlaces(d) is { } places) node["env_from_connections"] = places;
        // Absent for a program that runs in a repository, so such a definition keeps the hash it was approved at.
        if (d.Folder is not null) node["folder"] = OperatingSystem.IsWindows() ? d.Folder.ToLowerInvariant() : d.Folder;
        // Absent for a task without parameters, so such a definition keeps the hash it was approved at. The parameters
        // (names, kinds, ranges, choices) are pinned; the values a run gives are not, so Always allow covers each value that passes.
        if (d.Params.Count > 0) node["params"] = TaskParams.Json(d.Params);
        // Absent for a task with one command everywhere, so such a definition keeps the hash it was approved at. Otherwise every
        // system's command is pinned (not just the one that runs here), so changing any of them asks again.
        if (d.OsCommands.Count > 0)
            node["os_commands"] = new JsonObject(d.OsCommands.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key,
                new JsonObject { ["program"] = kv.Value.Program, ["args"] = new JsonArray(kv.Value.Args.Select(a => (JsonNode?)a).ToArray()) })));
        var json = node.ToJsonString();
        return (json, Sha256(json));
    }

    /// <summary>
    /// The rule "a secret's place changed asks again", in one place: where each of a task's secrets comes from (the
    /// variable's name, the Connection by id and by the name the person was shown, and its field), sorted by variable,
    /// never a value. It is part of the pinned definition (<see cref="Definition"/>), so "Always allow" stops covering a
    /// task when any place changes, and replacing a value inside the Connection changes nothing here and asks nothing.
    /// Null when the task takes nothing from a Connection.
    /// </summary>
    public static JsonArray? SecretPlaces(HostTaskDef d) =>
        d.EnvFromConnections.Count == 0 ? null
        : new JsonArray(d.EnvFromConnections.OrderBy(b => b.Name, StringComparer.Ordinal).Select(b => (JsonNode?)new JsonObject
        {
            ["name"] = b.Name, ["connection_id"] = b.ConnectionId, ["field"] = b.Field, ["connection_name"] = b.ConnectionName,
        }).ToArray());

    /// <summary>True when a secret's place differs between the approved definition and this one (<see cref="SecretPlaces"/>): it asks again.</summary>
    public static bool SecretPlaceChanged(HostTaskDef approved, HostTaskDef now) =>
        !JsonNode.DeepEquals(SecretPlaces(approved), SecretPlaces(now));

    /// <summary>SHA-256 over the sorted "path NUL blob" lines of the pinned files, as read from the commit.</summary>
    public static string FilesHash(IReadOnlyList<(string Path, string Blob)> files) =>
        Sha256(string.Concat(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Path + "\0" + f.Blob + "\n")));

    public static string FilesJson(IReadOnlyList<(string Path, string Blob)> files) =>
        new JsonArray(files.Select(f => (JsonNode?)new JsonObject { ["path"] = f.Path, ["blob"] = f.Blob }).ToArray()).ToJsonString();

    // ------------------------------------------------------------------ files outside every repository

    /// <summary>How many files outside the repositories one command pins at most; past it the command is refused.</summary>
    public const int MaxOutsideFiles = 50;

    /// <summary>The content identity of a pinned file that is in no repository: "sha256:" and the hash of its bytes.</summary>
    public static string ContentId(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// The files a command names that are in no repository of the team, each with its content identity: the program when
    /// it is given as a path, and every argument that is the path of a file (a full path, or one relative to the folder
    /// it runs in). A repository's files are pinned from its commit (<see cref="Compute"/>); these are pinned by their
    /// bytes on the disk, so "always" stops covering the command when one of them changes. A program found by its name
    /// on the PATH is pinned by its full path only.
    /// </summary>
    /// <param name="programPath">The program's full path when it was given as a path outside the repositories, else null.</param>
    /// <param name="inRepository">Whether a full path lies in a repository of the team (those files are not pinned here).</param>
    public static IReadOnlyList<(string Path, string Blob)> OutsideFiles(string? programPath, IReadOnlyList<string> args, string workdirPath, Func<string, bool> inRepository)
    {
        var picked = new Dictionary<string, string>(TrackedTree.PathComparer);
        void Add(string full)
        {
            if (picked.ContainsKey(full) || inRepository(full) || !File.Exists(full)) return;
            if (picked.Count >= MaxOutsideFiles) throw new ArgumentException($"the command names more than {MaxOutsideFiles} files outside the team's repositories");
            try { picked[full] = ContentId(full); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ArgumentException($"the file {full} cannot be read, so it cannot be pinned"); }
        }
        if (programPath is not null) Add(programPath);
        foreach (var a in args)
        {
            if (a.Length == 0 || a.StartsWith('-') || a.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0) continue;
            string full;
            try { full = System.IO.Path.GetFullPath(System.IO.Path.Combine(workdirPath, a)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            Add(full);
        }
        return picked.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static string Short(string sha) => sha[..Math.Min(8, sha.Length)];

    // ------------------------------------------------------------------ "what changed since you approved"

    public const int MaxDiffLinesPerFile = 200, MaxDiffLinesTotal = 1000;

    public static async Task<JsonObject> DescribeChangeAsync(ApprovalRow old, string newDefJson, PinSet newPins, string newCommit, string newDefHash, string newFilesHash,
        string pinMode, RepoGit? repo, CancellationToken ct)
    {
        var result = new JsonObject { ["approvedCommit"] = old.CommitSha, ["currentCommit"] = newCommit };

        var definition = new JsonArray();
        var was = JsonNode.Parse(old.DefinitionJson)!.AsObject();
        var now = JsonNode.Parse(newDefJson)!.AsObject();
        foreach (var key in was.Select(kv => kv.Key).Union(now.Select(kv => kv.Key)))
        {
            var a = was[key]?.ToJsonString();
            var b = now[key]?.ToJsonString();
            if (a != b) definition.Add(new JsonObject { ["field"] = key, ["old"] = a, ["new"] = b });
        }
        result["definition"] = definition;

        var oldFiles = (JsonNode.Parse(old.FilesJson) as JsonArray ?? []).ToDictionary(n => n!["path"]!.GetValue<string>(), n => n!["blob"]!.GetValue<string>(), TrackedTree.PathComparer);
        var newFiles = newPins.Files.ToDictionary(f => f.Path, f => f.Blob, TrackedTree.PathComparer);
        // No repository (the program runs in a folder of the team outside one): the changed files are named, without a diff.
        var reachable = repo is not null && (old.CommitSha == newCommit || (await repo.TryAsync(ct, "cat-file", "-e", old.CommitSha + "^{commit}")).ExitCode == 0);
        var files = new JsonArray();
        var budget = MaxDiffLinesTotal;
        foreach (var path in oldFiles.Keys.Union(newFiles.Keys).Order(StringComparer.Ordinal))
        {
            var hadOld = oldFiles.TryGetValue(path, out var oldBlob);
            var hasNew = newFiles.TryGetValue(path, out var newBlob);
            if (hadOld && hasNew && oldBlob == newBlob) continue;
            var entry = new JsonObject { ["path"] = path, ["change"] = !hadOld ? "added" : !hasNew ? "removed" : "changed", ["oldBlob"] = oldBlob, ["newBlob"] = newBlob };
            if (reachable && budget > 0 && !System.IO.Path.IsPathFullyQualified(path))
            {
                var d = await repo!.TryAsync(ct, "diff", "--no-ext-diff", "--no-textconv", "--no-color", old.CommitSha + ".." + newCommit, "--", path);
                if (d.ExitCode == 0 && d.Stdout.Length > 0)
                {
                    var lines = d.Stdout.Split('\n');
                    var take = Math.Min(Math.Min(lines.Length, MaxDiffLinesPerFile), budget);
                    budget -= take;
                    entry["diff"] = string.Join('\n', lines.Take(take));
                    if (lines.Length > take) entry["diffMoreLines"] = lines.Length - take;
                }
            }
            files.Add(entry);
        }
        result["files"] = files;
        result["diffAvailable"] = reachable;

        if (pinMode == PinModes.Commit && old.CommitSha != newCommit)
        {
            var log = reachable ? await repo!.TryAsync(ct, "log", "--oneline", "--no-color", "-n", "50", old.CommitSha + ".." + newCommit) : null;
            var stat = reachable ? await repo!.TryAsync(ct, "diff", "--stat", "--no-ext-diff", "--no-color", old.CommitSha + ".." + newCommit) : null;
            result["commits"] = log?.ExitCode == 0 ? log.Stdout : null;
            result["stat"] = stat?.ExitCode == 0 ? stat.Stdout : null;
        }
        result["definitionHashChanged"] = old.DefinitionHash != newDefHash;
        result["filesHashChanged"] = old.FilesHash != newFilesHash;
        return result;
    }
}
