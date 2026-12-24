using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Ops;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Teams;

/// <summary>What an export carries: its profile and the optional parts chosen (<see cref="TeamExportProfile"/>).</summary>
/// <param name="Profile"><c>essentials</c>, or <c>everything</c> for an export that carries all the walk finds.</param>
/// <param name="Parts">The optional parts chosen; for <c>everything</c> none are listed.</param>
public sealed record ExportOptions(string Profile, IReadOnlyList<PackagePart> Parts)
{
    /// <summary>The default: the team without its history, member clones or member homes.</summary>
    public static ExportOptions Essentials { get; } = new(TeamPackageImport.ProfileEssentials, []);

    /// <summary>
    /// Every row and file the walk finds, as before profiles: homes and transcripts too. Not offered on the wire; the import
    /// reads such a package as a legacy one.
    /// </summary>
    public static ExportOptions Everything { get; } = new(TeamPackageImport.ProfileEverything, []);

    /// <summary>
    /// The export also writes <c>setup.json</c> (what a move that creates needs: <see cref="TeamLinkSetup"/>) and lists it in the manifest.
    /// Off by default: a file export and today's move give the package they always gave.
    /// </summary>
    public bool WithSetup { get; init; }

    /// <summary>The export carries everything the walk finds.</summary>
    public bool IsEverything => Profile == TeamPackageImport.ProfileEverything;

    /// <summary>The part chosen under <paramref name="key"/>, or null.</summary>
    public PackagePart? Part(string key) => Parts.FirstOrDefault(p => p.Key == key);

    /// <summary>The export carries the part <paramref name="key"/> (always, for everything).</summary>
    public bool Carries(string key) => IsEverything || Part(key) is not null;

    /// <summary>The member home files chosen, relative to the team folder.</summary>
    public IReadOnlyList<string> HomeFiles => Part(TeamExportProfile.HomeFiles)?.Files ?? [];

    /// <summary>The oldest time a part with a day limit keeps, or null when it keeps everything (or is not chosen).</summary>
    public DateTimeOffset? Since(string key, DateTimeOffset now) => Part(key)?.Days is { } days ? now.AddDays(-days) : null;

    /// <summary>The manifest's <c>parts</c>: <c>[{ key, days, files }]</c>; files are listed for homeFiles only.</summary>
    public JsonArray ManifestParts() =>
        new([.. Parts.Select(p => (JsonNode?)new JsonObject
        {
            ["key"] = p.Key,
            ["days"] = p.Days,
            ["files"] = new JsonArray([.. p.Files.Select(f => (JsonNode?)f)]),
        })]);
}

/// <summary>One optional part as team Settings &gt; Data and the export dialog list it.</summary>
public sealed record ExportPartInfo(string Key, string Label, bool HasDays);

/// <summary>A file in a member's home that an export can carry when the person ticks it.</summary>
/// <param name="Member">The member whose home holds it.</param>
/// <param name="Path">Relative to the team folder, with <c>/</c>: <c>members/&lt;member&gt;/home/...</c>.</param>
/// <param name="Bytes">Its size.</param>
public sealed record HomeFileCandidate(string Member, string Path, long Bytes);

/// <summary>
/// Export profiles. Essentials (the default) carries the team, its members, skills, lessons, settings, backlog, the goals of
/// its deliverables, open deliverables, documents, scripts, triggers, host programs, variable names and the repositories; never member clones,
/// and of the member homes only the files the person ticked. Optional parts add history, each with "last N days" where
/// it applies. A deliverable left out takes with it every row that points at it, and every row that points at one of those
/// (<see cref="TeamPackageSchema.LeftOut"/>), so a package holds no row that points at a row it does not hold. Temp folders, sandbox profiles, tool caches, build output, worktrees and sign-in files are never carried.
/// </summary>
public static class TeamExportProfile
{
    /// <summary>The optional parts' keys.</summary>
    public const string ClosedDeliverables = "closedDeliverables", Transcripts = "transcripts", ScriptRuns = "scriptRuns",
        HostRuns = "hostRuns", Logs = "logs", HomeFiles = TeamPackageImport.HomeFilesPart;

    /// <summary>The label of the essentials profile.</summary>
    public const string EssentialsLabel = "Essentials";

    /// <summary>What essentials carries, in the words the dialog shows.</summary>
    public static readonly IReadOnlyList<string> EssentialsIncludes =
    [
        "team and members", "skills and lessons", "settings", "backlog", "goals", "open deliverables", "documents", "scripts and triggers",
        "host programs", "team variable names", "repositories",
    ];

    /// <summary>The includes whose bytes the estimate does not count: they are database rows, and the estimate sizes files and repositories.</summary>
    public static readonly IReadOnlyList<string> EssentialsNotCounted =
        [.. EssentialsIncludes.Where(i => i is not ("documents" or "repositories"))];

    /// <summary>The optional parts, in the order they are shown.</summary>
    public static readonly IReadOnlyList<ExportPartInfo> Parts =
    [
        new(ClosedDeliverables, "Closed and expired deliverables", true),
        new(Transcripts, "Run transcripts", true),
        new(ScriptRuns, "Script-run history", true),
        new(HostRuns, "Host-run records", true),
        new(Logs, "Logs", true),
        new(HomeFiles, "Large files in member homes", false),
    ];

    /// <summary>A home file at least this big is listed for the person to tick.</summary>
    public const long HomeFileMinBytes = 10L * 1024 * 1024;

    /// <summary>At most this many home files are listed.</summary>
    public const int HomeFilesListed = 50;

    /// <summary>The longest day limit a part takes.</summary>
    public const int MaxDays = 36500;

    /// <summary>
    /// The options a caller sent: <paramref name="profile"/> (missing or null: essentials) and <paramref name="parts"/>
    /// (<c>[{ key, days?, files? }]</c>). Refused with <c>bad_profile</c> or <c>bad_parts</c>; home files are checked on
    /// disk by <see cref="CheckHomeFiles"/>.
    /// </summary>
    public static ExportOptions Parse(JsonNode? profile, JsonNode? parts)
    {
        if (profile is not null)
        {
            if (profile is not JsonValue pv || !pv.TryGetValue<string>(out var name) || name != TeamPackageImport.ProfileEssentials)
                throw new PackageRefusal("bad_profile", $"'{profile.ToJsonString()}' is not an export profile: say essentials");
        }
        if (parts is null) return ExportOptions.Essentials;
        if (parts is not JsonArray list) throw new PackageRefusal("bad_parts", "parts is a list of { key, days, files }");
        var chosen = new List<PackagePart>();
        foreach (var node in list)
        {
            if (node is not JsonObject o || o["key"] is not JsonValue kv || !kv.TryGetValue<string>(out var key))
                throw new PackageRefusal("bad_parts", "each part is { key, days, files }");
            var info = Parts.FirstOrDefault(p => p.Key == key)
                ?? throw new PackageRefusal("bad_parts", $"'{key}' is not an export part: say {string.Join(", ", Parts.Select(p => p.Key))}");
            if (chosen.Any(c => c.Key == key)) throw new PackageRefusal("bad_parts", $"'{key}' is listed twice");
            int? days = null;
            if (o["days"] is { } d)
            {
                if (!info.HasDays) throw new PackageRefusal("bad_parts", $"'{key}' takes no day limit");
                if (d is not JsonValue dv || !dv.TryGetValue<int>(out var n) || n < 1 || n > MaxDays)
                    throw new PackageRefusal("bad_parts", $"the days of '{key}' are a whole number from 1 to {MaxDays.ToString(CultureInfo.InvariantCulture)}, or null for all");
                days = n;
            }
            var files = new List<string>();
            if (o["files"] is { } f)
            {
                if (f is not JsonArray fa) throw new PackageRefusal("bad_parts", $"the files of '{key}' are a list of paths");
                foreach (var fn in fa)
                {
                    if (fn is not JsonValue fv || !fv.TryGetValue<string>(out var path)) throw new PackageRefusal("bad_parts", $"the files of '{key}' are a list of paths");
                    if (key != HomeFiles) throw new PackageRefusal("bad_parts", $"'{key}' takes no files");
                    if (!IsHomePath(path)) throw new PackageRefusal("bad_parts", $"'{path}' is not a file in a member's home (members/<member>/home/...)");
                    if (!files.Contains(path, StringComparer.Ordinal)) files.Add(path);
                }
            }
            if (key == HomeFiles && files.Count == 0) continue;
            chosen.Add(new PackagePart(key, days, files));
        }
        return new ExportOptions(TeamPackageImport.ProfileEssentials, [.. Parts.Select(p => chosen.FirstOrDefault(c => c.Key == p.Key)).OfType<PackagePart>()]);
    }

    /// <summary>
    /// The history tables each optional part carries, with the column that holds when a row happened (for the day limit).
    /// A table not named here is in essentials.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string Part, string At)> HistoryTables = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["transcripts"] = (Transcripts, "started_at"),
        ["script_runs"] = (ScriptRuns, "started_at"),
        ["host_task_runs"] = (HostRuns, "started_at"),
        ["gateway_events"] = (Logs, "at"),
        ["usage_events"] = (Logs, "at"),
        ["code_events"] = (Logs, "at"),
        ["integration_calls"] = (Logs, "at"),
    };

    /// <summary>
    /// The condition that picks the rows of <paramref name="table"/> the export carries, from the one that picks the team's
    /// rows (<paramref name="teamWhere"/>), or null when the table is left out: a history table whose part is not chosen.
    /// A part with a day limit keeps the rows from <paramref name="now"/> less that many days.
    /// </summary>
    public static string? RowsWhere(string table, string teamWhere, ExportOptions options, DateTimeOffset now)
    {
        if (options.IsEverything || !HistoryTables.TryGetValue(table, out var history)) return teamWhere;
        if (!options.Carries(history.Part)) return null;
        if (options.Since(history.Part, now) is not { } since) return teamWhere;
        var at = since.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return $"({teamWhere}) AND julianday(\"{history.At}\") >= julianday('{at}')";
    }

    /// <summary>
    /// A deliverable has ended (closed, completed or expired): its newest end message is newer than its newest instruction.
    /// <c>h</c> is its <c>deliverable_heads</c> row.
    /// </summary>
    private const string Ended = "h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end)";

    /// <summary>
    /// The query of the deliverables an export leaves out (their ids, which are message seqs), or null when it leaves none
    /// out: essentials leaves out every deliverable that has ended; the closedDeliverables part brings them back, with a day
    /// limit only those that ended (their newest end message) from <paramref name="now"/> less that many days. An open
    /// deliverable is never left out.
    /// </summary>
    public static string? LeftOutDeliverables(ExportOptions options, DateTimeOffset now)
    {
        if (options.IsEverything) return null;
        var part = options.Part(ClosedDeliverables);
        if (part is null) return $"SELECT h.id FROM deliverable_heads h WHERE {Ended}";
        if (options.Since(ClosedDeliverables, now) is not { } since) return null;
        var at = since.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return $"SELECT h.id FROM deliverable_heads h JOIN messages e ON e.seq = h.last_end WHERE {Ended} AND julianday(e.occurred_at) < julianday('{at}')";
    }

    /// <summary>A path relative to the team folder that lies inside a member's home: <c>members/&lt;member&gt;/home/&lt;file&gt;</c>.</summary>
    public static bool IsHomePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':') || path.StartsWith('/')) return false;
        var parts = path.Split('/');
        return parts.Length >= 4 && parts[0] == "members" && parts[2] == "home" && parts.All(p => p.Length > 0 && p != "." && p != "..");
    }

    /// <summary>
    /// Why a file of a member's home is never carried, or null: it is in a temp folder, a worktree, a sandbox profile, a
    /// tool cache or build output, or it looks like a sign-in. <paramref name="below"/> is the file's path below the home.
    /// </summary>
    public static string? NeverCarried(IReadOnlyList<string> below, string homePath)
    {
        if (below.Count == 0) return null;
        if (below.Count > 1)
        {
            if (below[0].Equals(RunProfileCleanup.TempFolder, StringComparison.OrdinalIgnoreCase)) return "a temp folder";
            if (RunProfileCleanup.IsWorktreeName(below[0])) return "a worktree";
            if (below.Count > 4 && below[0].Equals("AppData", StringComparison.OrdinalIgnoreCase) && below[1].Equals("Local", StringComparison.OrdinalIgnoreCase)
                && below[2].Equals("Packages", StringComparison.OrdinalIgnoreCase) && below[3].StartsWith(RunProfileCleanup.ProfilePrefix, StringComparison.OrdinalIgnoreCase))
                return "a sandbox profile";
            var dir = homePath;
            for (var i = 0; i < below.Count - 1; i++)
            {
                dir = System.IO.Path.Combine(dir, below[i]);
                if (TeamPackage.FolderRule([.. below.Take(i + 1)], dir) is { } rule) return rule;
            }
        }
        return TeamPackage.LooksLikeCredential("home/" + string.Join('/', below)) ? "a sign-in or secret" : null;
    }

    /// <summary>
    /// Checks each chosen home file against the team folder: it must be a file (not a link) in a member's home that is
    /// carried. Refused with <c>bad_parts</c> naming the first that is not.
    /// </summary>
    public static void CheckHomeFiles(string teamRoot, IEnumerable<string> files)
    {
        foreach (var path in files)
        {
            if (!IsHomePath(path)) throw new PackageRefusal("bad_parts", $"'{path}' is not a file in a member's home (members/<member>/home/...)");
            var segments = path.Split('/');
            var home = System.IO.Path.Combine(teamRoot, segments[0], segments[1], segments[2]);
            var full = System.IO.Path.Combine([teamRoot, .. segments]);
            if (!File.Exists(full) || PathLinks.IsLink(full) || AnyLink(home, segments.Skip(3).SkipLast(1)))
                throw new PackageRefusal("bad_parts", $"'{path}' is not a file in a member's home");
            if (NeverCarried([.. segments.Skip(3)], home) is { } why)
                throw new PackageRefusal("bad_parts", $"'{path}' is never carried: it is in {why}");
        }
    }

    private static bool AnyLink(string home, IEnumerable<string> folders)
    {
        var dir = home;
        if (PathLinks.IsLink(dir)) return true;
        foreach (var f in folders)
        {
            dir = System.IO.Path.Combine(dir, f);
            if (PathLinks.IsLink(dir)) return true;
        }
        return false;
    }

    /// <summary>
    /// The files in members' homes of at least <paramref name="minBytes"/> that an export may carry (none in a folder that
    /// is never carried, no sign-in, no link), largest first, at most <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<HomeFileCandidate> HomeFileCandidates(string teamRoot, long minBytes = HomeFileMinBytes, int max = HomeFilesListed, CancellationToken ct = default)
    {
        var found = new List<HomeFileCandidate>();
        var members = System.IO.Path.Combine(teamRoot, "members");
        if (!Directory.Exists(members)) return found;
        foreach (var memberDir in SafeDirs(members))
        {
            var member = System.IO.Path.GetFileName(memberDir);
            var home = System.IO.Path.Combine(memberDir, "home");
            if (!Directory.Exists(home) || PathLinks.IsLink(home)) continue;
            void Visit(string dir, List<string> below)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var file in SafeFiles(dir))
                {
                    var name = System.IO.Path.GetFileName(file);
                    List<string> at = [.. below, name];
                    long size;
                    try
                    {
                        if (PathLinks.IsLink(file)) continue;
                        size = new FileInfo(file).Length;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                    if (size < minBytes || NeverCarried(at, home) is not null) continue;
                    found.Add(new HomeFileCandidate(member, $"members/{member}/home/{string.Join('/', at)}", size));
                }
                foreach (var sub in SafeDirs(dir))
                {
                    if (PathLinks.IsLink(sub)) continue;
                    List<string> next = [.. below, System.IO.Path.GetFileName(sub)];
                    // A folder that is never carried is not entered: its files are never listed.
                    if (NeverCarried([.. next, "x"], home) is { } why && why != "a sign-in or secret") continue;
                    Visit(sub, next);
                }
            }
            Visit(home, []);
        }
        return [.. found.OrderByDescending(f => f.Bytes).ThenBy(f => f.Path, StringComparer.Ordinal).Take(max)];
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeFiles(string dir)
    {
        try { return Directory.GetFiles(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}
