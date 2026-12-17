using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// team_settings.repo_path is stored relative to the app's data folder and host_task_runs.repo_path / log_path relative to the
/// run's team folder, with '/'; older whole paths are rewritten when the app starts, a path outside its root is left as it is,
/// and every reader returns the same place either way.
/// </summary>
public class SettingsAndRunPathStorageTests
{
    private static string? Raw(TeamsFixture f, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        return c.ScalarString(sql, args);
    }

    private static void Run(TeamsFixture f, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        c.Exec(sql, args);
    }

    private static long TeamId(TeamsFixture f) => long.Parse(Raw(f, "SELECT id FROM teams WHERE name = 'Alpha';")!);

    private static void InsertRun(TeamsFixture f, long team, string repo, string? log) =>
        Run(f, "INSERT INTO host_task_runs (team_id, task_name, repo_path, log_path, started_at, state) VALUES ($t, 'build', $r, $l, 'x', 'done');",
            ("$t", team), ("$r", repo), ("$l", log));

    [Fact]
    public void WholePaths_AreRewrittenRelative_OutsidePathsStay_AndASecondStartChangesNothing()
    {
        using var f = new TeamsFixture();
        f.Team();
        var t = TeamId(f);
        var root = f.Repos.TeamRoot("Alpha");
        var cloned = Path.Combine(f.AppRoot, "repos", "alpha");
        var picked = Path.Combine(f.Db.Dir, "elsewhere", "picked");
        Run(f, "INSERT INTO team_settings (team_id, repo_path, updated_at) VALUES ($t, $p, 'now') ON CONFLICT (team_id) DO UPDATE SET repo_path = excluded.repo_path;", ("$t", t), ("$p", cloned));
        InsertRun(f, t, Path.Combine(root, "repo"), Path.Combine(root, "documents", "task-runs", "a.log"));
        InsertRun(f, t, picked, Path.Combine(f.Db.Dir, "logs", "b.log"));
        InsertRun(f, t, picked, null);

        _ = new TeamRepos(f.AppRoot, f.Db.ConnectionString);
        var snapshot = Snapshot(f);
        _ = new TeamRepos(f.AppRoot, f.Db.ConnectionString);

        Assert.Equal("repos/alpha", Raw(f, "SELECT repo_path FROM team_settings WHERE team_id = $t;", ("$t", t)));
        Assert.Equal("repo", Raw(f, "SELECT repo_path FROM host_task_runs WHERE id = 1;"));
        Assert.Equal("documents/task-runs/a.log", Raw(f, "SELECT log_path FROM host_task_runs WHERE id = 1;"));
        Assert.Equal(picked, Raw(f, "SELECT repo_path FROM host_task_runs WHERE id = 2;"));
        Assert.Equal(Path.Combine(f.Db.Dir, "logs", "b.log"), Raw(f, "SELECT log_path FROM host_task_runs WHERE id = 2;"));
        Assert.Null(Raw(f, "SELECT log_path FROM host_task_runs WHERE id = 3;"));
        Assert.Equal(snapshot, Snapshot(f));
    }

    private static string Snapshot(TeamsFixture f)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        var rows = c.Query("SELECT 'r' || id || ':' || repo_path || '|' || COALESCE(log_path, '-') FROM host_task_runs ORDER BY id;", r => r.GetString(0));
        return string.Join("\n", rows) + "\n" + c.ScalarString("SELECT COALESCE(repo_path, '-') FROM team_settings;");
    }

    [Fact]
    public void TheStoreReadsRelativeAndWholeRunPathsAsTheSamePlace_AndWritesRelative()
    {
        using var f = new TeamsFixture();
        f.Team();
        var t = TeamId(f);
        var root = f.Repos.TeamRoot("Alpha");
        var repo = Path.Combine(root, "repo");
        var log = Path.Combine(root, "documents", "task-runs", "a.log");
        var store = new HostTaskStore(f.Db.ConnectionString, TimeProvider.System, f.AppRoot);
        var task = store.Save(t, HostTaskDef.Make("build", "dotnet", ["build"]), "tester");

        var id = store.InsertRun(task, repo, null, "Alpha/Ada", "c", "d", "f", "p", null, null);
        Assert.Equal("repo", Raw(f, "SELECT repo_path FROM host_task_runs WHERE id = $i;", ("$i", id)));
        Assert.Equal(id, store.RunningRunInRepo(repo)!.Id);
        store.FinishRun(id, "done", 0, false, null, 1, false, log, "sha", null, false);

        Assert.Equal("documents/task-runs/a.log", Raw(f, "SELECT log_path FROM host_task_runs WHERE id = $i;", ("$i", id)));
        Assert.Equal(log, store.Run(id)!.LogPath);
        Assert.Equal(log, store.Runs(task.Id).Single().LogPath);
        Assert.Equal(log, store.RecentRuns(t, 5).Single().LogPath);

        // An older run stored whole, and one that lives outside the team's folder, read as they are.
        Run(f, "UPDATE host_task_runs SET log_path = $l WHERE id = $i;", ("$l", log), ("$i", id));
        Assert.Equal(log, store.Run(id)!.LogPath);
        var outside = Path.Combine(f.Db.Dir, "other", "x.log");
        var second = store.InsertRun(task, Path.Combine(f.Db.Dir, "picked"), null, null, "c", "d", "f", "p", null, null);
        store.FinishRun(second, "done", 0, false, null, 1, false, outside, "sha", null, false);
        Assert.Equal(outside, Raw(f, "SELECT log_path FROM host_task_runs WHERE id = $i;", ("$i", second)));
        Assert.Equal(outside, store.Run(second)!.LogPath);
    }

    [Fact]
    public void ATeamSettingsRepoPath_IsWrittenRelative_AndReadBackWhole_ByTheBusStore()
    {
        using var f = new TeamsFixture();
        f.Team();
        var t = TeamId(f);
        var cloned = Path.Combine(f.AppRoot, "repos", "alpha");
        var picked = Path.Combine(f.Db.Dir, "elsewhere", "picked");
        using var store = new BusStore(f.Db.ConnectionString) { AppDataRoot = f.AppRoot };

        store.SetTeamRepo(t, cloned);
        Assert.Equal("repos/alpha", Raw(f, "SELECT repo_path FROM team_settings WHERE team_id = $t;", ("$t", t)));
        Assert.Equal(cloned, store.Team(t)!.RepoPath);

        store.SetTeamRepo(t, picked);
        Assert.Equal(picked, Raw(f, "SELECT repo_path FROM team_settings WHERE team_id = $t;", ("$t", t)));
        Assert.Equal(picked, store.Team(t)!.RepoPath);

        Run(f, "UPDATE team_settings SET repo_path = $p WHERE team_id = $t;", ("$p", cloned), ("$t", t));
        Assert.Equal(cloned, store.Team(t)!.RepoPath);
        Assert.Equal(cloned, store.Teams().Single().RepoPath);
    }
}
