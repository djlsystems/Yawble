using Microsoft.Data.Sqlite;
using Yawble.Core.Ops;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One data group of the database: its rows and about how many bytes they hold.</summary>
public sealed record DataGroupSize(string Key, string Label, long Rows, long Bytes);

/// <summary>
/// A file under the team's folder or a folder measured whole. In the largest list of other home files: Member is the folder
/// name (null when the path is not under a member), Removable whether the person may delete it as one home entry (the route's
/// check, except running), Kept "sign-in" for a protected entry, and TotalBytes everything deleting it would remove, which
/// is more than Bytes when it holds profiles, tool caches or build output that other kinds count.
/// </summary>
public sealed record DataPathSize(string Path, long Bytes, string? Member = null, bool Removable = false, string? Kept = null, long? TotalBytes = null);

/// <summary>A smaller part of a piece of an export estimate, such as one top-level folder of the documents.</summary>
public sealed record EstimateDetail(string Label, long Bytes);

/// <summary>One part of an export estimate that is counted by itself (the documents, one repository); the pieces add up to the estimate.</summary>
public sealed record EstimatePiece(string Key, string Label, long Bytes, IReadOnlyList<EstimateDetail> Detail);

/// <summary>One kind of file in the team's folder: its bytes, its file count and (other files in homes only) the largest folders.</summary>
public sealed record DataFileKind(string Kind, long Bytes, long Count, IReadOnlyList<DataPathSize> Largest);

/// <summary>One member's folders, measured.</summary>
/// <remarks>Deleted: the folder has no members row any more. FolderBytes: the whole members folder of the name.</remarks>
public sealed record DataMemberSize(string Member, bool Running, long HomeBytes, long CloneBytes, long WorktreeBytes, long ProfileBytes, long TempBytes,
    bool Deleted = false, long FolderBytes = 0);

/// <summary>
/// An export profile: what it includes and about how big its package is. Pieces add up to EstimateBytes, largest first;
/// NotCounted names the includes that carry database rows only, which the estimate does not size.
/// </summary>
public sealed record DataExportProfile(string Key, string Label, IReadOnlyList<string> Includes, long EstimateBytes,
    IReadOnlyList<EstimatePiece>? Pieces = null, IReadOnlyList<string>? NotCounted = null);

/// <summary>An optional export part: whether it takes a day limit and about how many bytes it adds with none.</summary>
public sealed record DataExportPart(string Key, string Label, bool HasDays, long EstimateBytes);

/// <summary>
/// The backlog items an export of the team carries (Items, of which Archived are archived), and NoTeam: the live items
/// meant for no team on this computer, which no export carries.
/// </summary>
public sealed record DataBacklogCounts(long Items, long Archived, long NoTeam);

/// <summary>
/// What team Settings &gt; Data and the export dialog show: the database by group, the files by kind, the members, the
/// profiles, the optional parts, the large member home files an export can carry and the backlog items it carries.
/// </summary>
public sealed record TeamDataReport(long TeamId, DateTimeOffset MeasuredAt, IReadOnlyList<DataGroupSize> Groups, IReadOnlyList<DataFileKind> Files,
    IReadOnlyList<DataMemberSize> Members, IReadOnlyList<DataExportProfile> Profiles, IReadOnlyList<DataExportPart> Parts, IReadOnlyList<HomeFileCandidate> HomeFiles,
    DataBacklogCounts? Backlog = null);

/// <summary>
/// Measures a team's data, read only: its database rows by data group, and its folder by kind of file. Links are not
/// followed. Sizes are about right, not exact: a row's bytes are the lengths of its values.
/// </summary>
public static class TeamDataDiagnostics
{
    /// <summary>The data groups, in the order they are shown.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Groups =
    [
        ("board", "Board"),
        ("deliverables", "Deliverables"),
        ("messages", "Messages"),
        ("runs", "Runs and transcripts"),
        ("scripts", "Scripts and script runs"),
        ("hostRuns", "Host runs"),
        ("lessons", "Lessons and retros"),
        ("settings", "Backlog and settings"),
    ];

    /// <summary>The kinds of file, in the order they are shown.</summary>
    public const string Documents = "documents", Bundles = "bundles", Clones = "clones", Worktrees = "worktrees", Profiles = "profiles",
        Temp = "temp", ToolCaches = "toolCaches", BuildOutput = "buildOutput", OtherHome = "otherHome";

    public static readonly IReadOnlyList<string> FileKinds = [Documents, Bundles, Clones, Worktrees, Profiles, Temp, ToolCaches, BuildOutput, OtherHome];

    /// <summary>How many of the largest folders of other home files are listed.</summary>
    public const int LargestCount = 10;

    /// <summary>The data group a team table belongs to; anything not named goes with the backlog and settings.</summary>
    public static string GroupOf(string table)
    {
        if (table.StartsWith("board_", StringComparison.Ordinal)) return "board";
        if (table.StartsWith("deliverable_", StringComparison.Ordinal)) return "deliverables";
        if (table is "messages" or "subscriptions" or "cursors" or "pending_deliveries") return "messages";
        if (table is "runs" or "transcripts" or "gateway_events" or "usage_events" or "sessions" or "wakes" || table.StartsWith("run_", StringComparison.Ordinal)) return "runs";
        if (table.StartsWith("script_", StringComparison.Ordinal)) return "scripts";
        if (table.StartsWith("host_task", StringComparison.Ordinal)) return "hostRuns";
        if (table is "skills" or "skill_versions") return "lessons";
        return "settings";
    }

    /// <summary>Rows and approximate bytes per data group, for the team's rows of every table that holds them.</summary>
    public static IReadOnlyList<DataGroupSize> MeasureDatabase(SqliteConnection c, long teamId, string teamName, CancellationToken ct = default)
    {
        var sums = Groups.ToDictionary(g => g.Key, _ => (Rows: 0L, Bytes: 0L), StringComparer.Ordinal);
        foreach (var (table, columns, where) in TeamPackageSchema.TeamRows(c))
        {
            ct.ThrowIfCancellationRequested();
            var length = columns.Count == 0 ? "0" : string.Join(" + ", columns.Select(col => $"IFNULL(length(\"{col}\"), 0)"));
            using var cmd = c.Command($"SELECT COUNT(*), IFNULL(SUM({length}), 0) FROM \"{table}\" WHERE {where};",
                ("$t", teamId), ("$name", teamName), ("$prefix", TeamPackageSchema.AddressPrefix(teamName)));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) continue;
            var key = GroupOf(table);
            var (rows, bytes) = sums[key];
            sums[key] = (rows + r.GetInt64(0), bytes + r.GetInt64(1));
        }
        return [.. Groups.Select(g => new DataGroupSize(g.Key, g.Label, sums[g.Key].Rows, sums[g.Key].Bytes))];
    }

    /// <summary>The team's backlog items (the rows an export carries, by team id) and the live ones that belong to no team here.</summary>
    public static DataBacklogCounts CountBacklog(SqliteConnection c, long teamId) => new(
        c.ScalarLong("SELECT COUNT(*) FROM backlog_items WHERE team_id = $t;", ("$t", teamId)),
        c.ScalarLong("SELECT COUNT(*) FROM backlog_items WHERE team_id = $t AND archived_at IS NOT NULL;", ("$t", teamId)),
        c.ScalarLong("SELECT COUNT(*) FROM backlog_items WHERE team_id IS NULL AND archived_at IS NULL;"));

    /// <summary>
    /// About how many bytes each optional export part adds, with no day limit: the team's rows of its history tables (as
    /// <see cref="MeasureDatabase"/> counts them), the transcript files for transcripts, and the listed files for home files.
    /// </summary>
    public static IReadOnlyList<DataExportPart> MeasureParts(SqliteConnection c, long teamId, string teamName, string? transcriptsRoot,
        IReadOnlyList<HomeFileCandidate> homeFiles, CancellationToken ct = default)
    {
        var bytes = TeamExportProfile.Parts.ToDictionary(p => p.Key, _ => 0L, StringComparer.Ordinal);
        foreach (var (table, columns, where) in TeamPackageSchema.TeamRows(c))
        {
            ct.ThrowIfCancellationRequested();
            if (!TeamExportProfile.HistoryTables.TryGetValue(table, out var history) || columns.Count == 0) continue;
            var length = string.Join(" + ", columns.Select(col => $"IFNULL(length(\"{col}\"), 0)"));
            bytes[history.Part] += c.ScalarLong($"SELECT IFNULL(SUM({length}), 0) FROM \"{table}\" WHERE {where};",
                ("$t", teamId), ("$name", teamName), ("$prefix", TeamPackageSchema.AddressPrefix(teamName)));
        }
        bytes[TeamExportProfile.ClosedDeliverables] += MeasureClosedDeliverables(c, teamId, teamName, ct);
        if (transcriptsRoot is not null) bytes[TeamExportProfile.Transcripts] += Measure(transcriptsRoot).Bytes;
        bytes[TeamExportProfile.HomeFiles] += homeFiles.Sum(h => h.Bytes);
        return [.. TeamExportProfile.Parts.Select(p => new DataExportPart(p.Key, p.Label, p.HasDays, bytes[p.Key]))];
    }

    /// <summary>
    /// About how many bytes the closedDeliverables part adds: the team's rows essentials leaves out with the ended
    /// deliverables (the same walk as the export, <see cref="TeamPackageSchema.LeftOut"/>), less those of history tables,
    /// which their own parts count.
    /// </summary>
    private static long MeasureClosedDeliverables(SqliteConnection c, long teamId, string teamName, CancellationToken ct)
    {
        if (TeamExportProfile.LeftOutDeliverables(ExportOptions.Essentials, DateTimeOffset.UtcNow) is not { } deliverables) return 0;
        var tables = TeamPackageSchema.Plan(c).Carried;
        var left = TeamPackageSchema.LeftOut(tables, deliverables);
        long total = 0;
        foreach (var t in tables)
        {
            ct.ThrowIfCancellationRequested();
            if (TeamExportProfile.HistoryTables.ContainsKey(t.Name) || !left.Rows.TryGetValue(t.Name, out var rows) || t.Columns.Count == 0) continue;
            var length = string.Join(" + ", t.Columns.Select(col => $"IFNULL(length(\"{col}\"), 0)"));
            total += c.ScalarLong($"SELECT IFNULL(SUM({length}), 0) FROM \"{t.Name}\" WHERE ({t.Where}) AND ({rows});",
                ("$t", teamId), ("$name", teamName), ("$prefix", TeamPackageSchema.AddressPrefix(teamName)));
        }
        return total;
    }

    /// <summary>What the walk of a team's folder found.</summary>
    public sealed record FolderMeasure(IReadOnlyList<DataFileKind> Files, IReadOnlyList<DataMemberSize> Members);

    /// <summary>
    /// The team's folder by kind of file, and each member's folders. <paramref name="members"/> are the team's members (a
    /// member folder on disk is measured too); <paramref name="running"/> says whether one has anything going.
    /// </summary>
    public static FolderMeasure MeasureFolder(string teamRoot, IEnumerable<string> members, Func<string, bool> running, CancellationToken ct = default)
    {
        var walk = new Walk(ct);
        var names = new List<string>();
        foreach (var m in members) if (!names.Contains(m, StringComparer.OrdinalIgnoreCase)) names.Add(m);
        var current = names.Count;
        foreach (var entry in Children(teamRoot))
        {
            if (entry.IsLink) continue;
            if (entry.Name.Equals("documents", StringComparison.OrdinalIgnoreCase)) walk.Add(Documents, entry.Path);
            else if (entry.Name.Equals("shared", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals("shared.git", StringComparison.OrdinalIgnoreCase)) walk.Add(Bundles, entry.Path);
            else if (entry.Name.Equals("reference", StringComparison.OrdinalIgnoreCase)) walk.Add(Clones, entry.Path);
            else if (entry.Name.Equals("members", StringComparison.OrdinalIgnoreCase) && entry.IsDirectory)
                foreach (var m in Children(entry.Path).Where(m => m.IsDirectory && !m.IsLink))
                    if (!names.Contains(m.Name, StringComparer.OrdinalIgnoreCase)) names.Add(m.Name);
        }
        var sizes = new List<DataMemberSize>();
        foreach (var (member, index) in names.Select((n, i) => (n, i)))
        {
            var folder = Path.Combine(teamRoot, "members", member);
            var before = walk.Snapshot();
            long home = 0;
            foreach (var entry in Children(folder))
            {
                if (entry.IsLink) continue;
                var rel = $"members/{member}/{entry.Name}";
                if (entry.Name.Equals("home", StringComparison.OrdinalIgnoreCase) && entry.IsDirectory) home = walk.Home(entry.Path, $"members/{member}/home");
                else if (entry.Name.Equals("repo", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals("repos", StringComparison.OrdinalIgnoreCase)) walk.Add(Clones, entry.Path);
                else walk.Add(OtherHome, entry.Path, rel);
            }
            var after = walk.Snapshot();
            long Delta(string kind) => after[kind] - before[kind];
            sizes.Add(new DataMemberSize(member, running(member), home, Delta(Clones), Delta(Worktrees), Delta(Profiles), Delta(Temp),
                index >= current, Measure(folder).Bytes));
        }
        return new FolderMeasure(walk.Kinds(), sizes);
    }

    /// <summary>The bytes of the team's folder: the sum of what <see cref="MeasureFolder"/> finds by kind, in one walk that <paramref name="ct"/> stops at any file.</summary>
    public static long FolderBytes(string teamRoot, CancellationToken ct = default)
    {
        long bytes = 0;
        foreach (var entry in Children(teamRoot))
        {
            if (entry.IsLink) continue;
            if (entry.Name.ToLowerInvariant() is "documents" or "shared" or "shared.git" or "reference") bytes += Measure(entry.Path, ct).Bytes;
            else if (entry.IsDirectory && entry.Name.Equals("members", StringComparison.OrdinalIgnoreCase))
                foreach (var member in Children(entry.Path).Where(m => m.IsDirectory && !m.IsLink))
                    foreach (var part in Children(member.Path).Where(p => !p.IsLink)) bytes += Measure(part.Path, ct).Bytes;
        }
        return bytes;
    }

    private sealed class Walk(CancellationToken ct)
    {
        private readonly Dictionary<string, (long Bytes, long Count)> _kinds = FileKinds.ToDictionary(k => k, _ => (0L, 0L), StringComparer.Ordinal);
        private readonly Dictionary<string, long> _other = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _totals = new(StringComparer.Ordinal);

        public Dictionary<string, long> Snapshot() => _kinds.ToDictionary(k => k.Key, k => k.Value.Bytes, StringComparer.Ordinal);

        public IReadOnlyList<DataFileKind> Kinds() => [.. FileKinds.Select(k => new DataFileKind(k, _kinds[k].Bytes, _kinds[k].Count,
            k == OtherHome ? [.. _other.Where(o => o.Value > 0).OrderByDescending(o => o.Value).ThenBy(o => o.Key, StringComparer.Ordinal).Take(LargestCount).Select(o => Largest(o.Key, o.Value))] : []))];

        private DataPathSize Largest(string path, long bytes)
        {
            var home = HomeEntryRules.TryParse(path, out _, out var entry);
            var kept = home && HomeEntryRules.IsProtected(entry);
            return new DataPathSize(path, bytes, HomeEntryRules.MemberOf(path), home && !kept, kept ? "sign-in" : null, Math.Max(bytes, _totals.GetValueOrDefault(path)));
        }

        /// <summary>
        /// Counts everything under <paramref name="path"/> (a file or a folder) for <paramref name="kind"/>; returns the bytes.
        /// <paramref name="otherKey"/> lists it among the other home files; <paramref name="totalKey"/> (default the same) is the
        /// entry whose total it adds to, so a folder counted under another kind still weighs in what deleting its entry removes.
        /// </summary>
        public long Add(string kind, string path, string? otherKey = null, string? totalKey = null)
        {
            var (bytes, count) = Measure(path);
            var (b, n) = _kinds[kind];
            _kinds[kind] = (b + bytes, n + count);
            if (otherKey is not null) _other[otherKey] = _other.GetValueOrDefault(otherKey) + bytes;
            if ((totalKey ?? otherKey) is { } total) _totals[total] = _totals.GetValueOrDefault(total) + bytes;
            return bytes;
        }

        /// <summary>A member's home, by kind; returns its bytes.</summary>
        public long Home(string home, string rel)
        {
            long total = 0;
            void Visit(string dir, List<string> below)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in Children(dir))
                {
                    if (entry.IsLink) continue;
                    var top = below.Count == 0 ? entry.Name : below[0];
                    var key = $"{rel}/{top}";
                    if (!entry.IsDirectory) { total += Add(OtherHome, entry.Path, key); continue; }
                    var path = new List<string>(below) { entry.Name };
                    var kind = below.Count == 0 && entry.Name.Equals(RunProfileCleanup.TempFolder, StringComparison.OrdinalIgnoreCase) ? Temp
                        : below.Count == 0 && RunProfileCleanup.IsWorktreeName(entry.Name) ? Worktrees
                        : below.Count == 3 && IsPackages(below) && entry.Name.StartsWith(RunProfileCleanup.ProfilePrefix, StringComparison.OrdinalIgnoreCase) ? Profiles
                        : TeamPackage.FolderRule(path, entry.Path) switch
                        {
                            TeamPackage.RuleToolCaches => ToolCaches,
                            TeamPackage.RuleBuildOutput => BuildOutput,
                            _ => null,
                        };
                    if (kind is not null) total += Add(kind, entry.Path, null, key);
                    else Visit(entry.Path, path);
                }
            }
            Visit(home, []);
            return total;
        }

        private static bool IsPackages(List<string> below) =>
            below[0].Equals("AppData", StringComparison.OrdinalIgnoreCase) && below[1].Equals("Local", StringComparison.OrdinalIgnoreCase)
            && below[2].Equals("Packages", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly EnumerationOptions Recurse = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>The bytes and file count under a file or a folder; links are neither followed nor counted.</summary>
    private static (long Bytes, long Count) Measure(string path, CancellationToken ct = default)
    {
        try
        {
            if (File.Exists(path)) return PathLinks.IsLink(path) ? (0, 0) : (new FileInfo(path).Length, 1);
            if (!Directory.Exists(path) || PathLinks.IsLink(path)) return (0, 0);
            long bytes = 0, count = 0;
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", Recurse))
            {
                ct.ThrowIfCancellationRequested();
                try { bytes += f.Length; count++; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return (bytes, count);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, 0); }
    }

    private static readonly DiskProfileFiles Disk = new();

    private static IReadOnlyList<ProfileEntry> Children(string folder) => Disk.Children(folder);
}
