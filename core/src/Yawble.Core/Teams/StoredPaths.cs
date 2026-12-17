using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// Paths kept in the database relative to a root with '/' (<see cref="RelativePaths"/>): a team's folder for what a team's own
/// runs leave in it (host_task_runs.repo_path, log_path), the app's data folder for a repository the app cloned
/// (team_settings.repo_path). A path outside its root stays as it is, and a stored path that is still whole is read as it is.
/// </summary>
public static class StoredPaths
{
    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The path to store for <paramref name="absolute"/>: relative to <paramref name="root"/> when it is inside it, else as given.</summary>
    public static string Store(string? root, string absolute)
    {
        if (root is null || !TeamBindings.IsAbsolute(absolute)) return absolute;
        var relative = RelativePaths.Relativize(root, absolute, Comparison);
        return string.IsNullOrEmpty(relative) ? absolute : relative;
    }

    /// <summary>A stored path made whole: a relative one is joined to <paramref name="root"/>; a whole one (older data, or outside the root) is as it is.</summary>
    public static string Whole(string? root, string stored) =>
        root is null || TeamBindings.IsAbsolute(stored) || string.IsNullOrEmpty(stored) || !RelativePaths.IsWellFormed(stored) ? stored : RelativePaths.Resolve(root, stored);

    /// <summary>The team's folder: &lt;app data&gt;/teams/&lt;its folder name&gt;, or null for a team that is not there.</summary>
    public static string? TeamRoot(SqliteConnection c, string appDataRoot, long teamId) =>
        c.ScalarString("SELECT COALESCE(NULLIF(folder, ''), name) FROM teams WHERE id = $t;", ("$t", teamId)) is { } folder
            ? Path.Combine(Path.GetFullPath(appDataRoot), "teams", TeamRepos.Segment(folder)) : null;

    /// <summary>
    /// Rewrites what older versions stored whole: team_settings.repo_path (relative to the data folder) and host_task_runs.repo_path
    /// and log_path (relative to the run's team's folder). A path outside its root stays as it is, so a second start changes nothing.
    /// </summary>
    public static void RelativizeAll(SqliteConnection c, string appDataRoot)
    {
        var data = Path.GetFullPath(appDataRoot);
        try
        {
            using var tx = c.BeginTransaction();
            foreach (var (team, path) in c.Query(tx, "SELECT team_id, repo_path FROM team_settings WHERE repo_path IS NOT NULL;", r => (r.GetInt64(0), r.GetString(1))))
            {
                var stored = Store(data, path);
                if (stored != path) c.Exec(tx, "UPDATE team_settings SET repo_path = $p WHERE team_id = $t;", ("$p", stored), ("$t", team));
            }
            var roots = new Dictionary<long, string?>();
            var runs = c.Query(tx, "SELECT id, team_id, repo_path, log_path FROM host_task_runs;",
                r => (Id: r.GetInt64(0), Team: r.GetInt64(1), Repo: r.IsDBNull(2) ? null : r.GetString(2), Log: r.IsDBNull(3) ? null : r.GetString(3)));
            foreach (var run in runs)
            {
                if (!TeamBindings.IsAbsolute(run.Repo) && !TeamBindings.IsAbsolute(run.Log)) continue;
                if (!roots.TryGetValue(run.Team, out var root)) roots[run.Team] = root = TeamRoot(c, data, run.Team);
                var repo = run.Repo is null ? null : Store(root, run.Repo);
                var log = run.Log is null ? null : Store(root, run.Log);
                if (repo != run.Repo || log != run.Log)
                    c.Exec(tx, "UPDATE host_task_runs SET repo_path = $r, log_path = $l WHERE id = $i;", ("$r", repo), ("$l", log), ("$i", run.Id));
            }
            tx.Commit();
        }
        catch (SqliteException) { /* a database without the tables yet: nothing to rewrite */ }
    }
}
