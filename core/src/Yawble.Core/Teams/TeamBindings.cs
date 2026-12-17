using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Yawble.Core.Policy;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One folder or program of the person's own that a team points at (a row of team_bindings).</summary>
public sealed record TeamBinding(long TeamId, string Kind, string Name, string HostPath, string Os);

/// <summary>
/// The team's bindings: absolute paths that belong to this computer. The one reader of team_bindings, and the migration step
/// that copies today's paths into it.
/// </summary>
public static partial class TeamBindings
{
    public const string MainRepo = "main_repo";
    public const string ExtraRepo = "extra_repo";
    public const string TeamFolder = "team_folder";
    public const string HostTaskProgram = "host_task_program";
    public const string WatchFolder = "watch_folder";
    public const string LoosenFolder = "loosen_folder";

    /// <summary>A team's bindings (of <paramref name="kind"/> when given), ordered by kind and name.</summary>
    public static List<TeamBinding> Read(SqliteConnection c, long teamId, string? kind = null) =>
        c.Query(
            "SELECT team_id, kind, name, host_path, os FROM team_bindings WHERE team_id = $t AND ($k IS NULL OR kind = $k) ORDER BY kind, name;",
            r => new TeamBinding(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)),
            ("$t", teamId), ("$k", kind));

    /// <summary>The host path bound under (team, kind, name), or null.</summary>
    public static string? HostPath(SqliteConnection c, long teamId, string kind, string name) =>
        c.ScalarString("SELECT host_path FROM team_bindings WHERE team_id = $t AND kind = $k AND name = $n;",
            ("$t", teamId), ("$k", kind), ("$n", name));

    /// <summary>Binds a path (a second bind of the same kind and name replaces the first).</summary>
    public static void Bind(SqliteConnection c, SqliteTransaction? tx, long teamId, string kind, string name, string hostPath) =>
        c.Exec(tx,
            "INSERT INTO team_bindings (team_id, kind, name, host_path, os) VALUES ($t, $k, $n, $p, $o) " +
            "ON CONFLICT (team_id, kind, name) DO UPDATE SET host_path = excluded.host_path, os = excluded.os;",
            ("$t", teamId), ("$k", kind), ("$n", name), ("$p", hostPath), ("$o", OsOf(hostPath)));

    [GeneratedRegex(@"^([A-Za-z]:[\\/]|\\\\)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsShape();

    /// <summary>True for a path that is absolute in some system's form (a drive, a UNC share or a leading '/').</summary>
    public static bool IsAbsolute(string? path) =>
        !string.IsNullOrEmpty(path) && (WindowsShape().IsMatch(path) || path[0] == '/');

    /// <summary>The system a path is written for, read from its shape; a shape that says nothing ("~/x") is this computer's.</summary>
    public static string OsOf(string path)
    {
        if (WindowsShape().IsMatch(path)) return TargetOs.Windows.Slug();
        if (path.StartsWith("/Users/", StringComparison.Ordinal) || path.StartsWith("/Volumes/", StringComparison.Ordinal)
            || path.StartsWith("/Applications/", StringComparison.Ordinal) || path.StartsWith("/Library/", StringComparison.Ordinal))
            return TargetOs.MacOS.Slug();
        return path.StartsWith('/') ? TargetOs.Linux.Slug() : TargetOsExtensions.Host.Slug();
    }

    /// <summary>
    /// The step of migration 0108: copies today's absolute machine paths into team_bindings. Nothing it reads is changed.
    /// A path under the team's own folders (the app-made repository, member clones) is not a machine path and is not copied.
    /// </summary>
    public static void Backfill(SqliteConnection c, SqliteTransaction tx)
    {
        void Add(long team, string kind, string name, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || (kind != LoosenFolder && !IsAbsolute(path))) return;
            Bind(c, tx, team, kind, name, path);
        }

        // The main repository a person picked (managed = 0); an app-made one lives in the team's folder.
        foreach (var (team, path) in c.Query(tx, "SELECT team_id, path FROM team_repos WHERE managed = 0;", r => (r.GetInt64(0), r.GetString(1))))
            Add(team, MainRepo, "main", path);

        // An extra repository: the folder the person picked (no source), or a source that is a folder on this computer.
        foreach (var (team, name, path, source) in c.Query(tx, "SELECT team_id, name, path, source FROM team_extra_repos;",
                     r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))))
            Add(team, ExtraRepo, name, source is null ? path : source);

        foreach (var (team, path) in c.Query(tx, "SELECT team_id, path FROM team_folders;", r => (r.GetInt64(0), r.GetString(1))))
            Add(team, TeamFolder, path, path);

        foreach (var (team, name, program) in c.Query(tx, "SELECT team_id, name, program FROM host_tasks;",
                     r => (r.GetInt64(0), r.GetString(1), r.GetString(2))))
            Add(team, HostTaskProgram, name, program);

        foreach (var (team, name, path) in c.Query(tx,
                     "SELECT team_id, name, watch_path FROM triggers WHERE watch_root = 'host' AND watch_path IS NOT NULL;",
                     r => (r.GetInt64(0), r.GetString(1), r.GetString(2))))
            Add(team, WatchFolder, name, path);

        // Folders a member's loosen block grants: filesystem.readonly and filesystem.readwrite.
        foreach (var (team, member, json) in c.Query(tx,
                     "SELECT m.team_id, m.name, p.loosen_json FROM member_policy p JOIN members m ON m.id = p.member_id WHERE p.loosen_json IS NOT NULL;",
                     r => (r.GetInt64(0), r.GetString(1), r.GetString(2))))
        {
            JsonNode? root;
            try { root = JsonNode.Parse(json); }
            catch (System.Text.Json.JsonException) { continue; }
            if (root?["filesystem"] is not JsonObject fs) continue;
            foreach (var access in new[] { "readonly", "readwrite" })
                if (fs[access] is JsonArray list)
                    foreach (var path in list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null))
                        Add(team, LoosenFolder, $"{member}|{access}|{path}", path);
        }
    }
}
