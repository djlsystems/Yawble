using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// Migration 0108 on a database the size of a real computer's (40 teams, hundreds of folders and tasks, 20,000 other rows):
/// every absolute machine path is copied into team_bindings, once, with the system its shape says; the paths under a team's
/// own folders are not; and every column the paths were copied from is exactly as it was. Fakes only: a temp SQLite file.
/// </summary>
public sealed class TeamBindingsMigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0108-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const int Teams = 40;

    private static void Run(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Rows(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read()) lines.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "<null>" : r.GetValue(i).ToString())));
        return string.Join("\n", lines);
    }

    private const string N = "WITH RECURSIVE n(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM n WHERE n < {0}) ";

    /// <summary>The columns 0108 reads: what must come out of the migration unchanged.</summary>
    private static readonly string[] Sources =
    [
        "SELECT team_id, path, managed FROM team_repos ORDER BY team_id",
        "SELECT team_id, name, path, source FROM team_extra_repos ORDER BY team_id, name",
        "SELECT team_id, path, access FROM team_folders ORDER BY team_id, path",
        "SELECT team_id, name, program, workdir FROM host_tasks ORDER BY id",
        "SELECT team_id, name, watch_root, watch_path FROM triggers ORDER BY id",
        "SELECT member_id, loosen_json FROM member_policy ORDER BY member_id",
        "SELECT id, team_id, name FROM members ORDER BY id",
    ];

    private void Fill()
    {
        TeamLinkTests.MigrateBefore(Cs, "0108_team_bindings");
        using var c = new SqliteConnection(Cs);
        c.Open();
        using var tx = c.BeginTransaction();
        Run(c, tx, string.Format(N, Teams) + "INSERT INTO teams (id, name, created_at) SELECT n, 'Team ' || n, 'then' FROM n;");
        Run(c, tx, string.Format(N, Teams * 2) + "INSERT INTO members (id, team_id, name, role, created_at) SELECT n, (n + 1) / 2, CASE WHEN n % 2 = 1 THEN 'Manager' ELSE 'Dev' END, CASE WHEN n % 2 = 1 THEN 'manager' ELSE 'member' END, 'then' FROM n;");
        // Odd teams: a main repository the person picked; even teams: one the app made.
        Run(c, tx, string.Format(N, Teams) + "INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) SELECT n, CASE WHEN n % 2 = 1 THEN 'C:\\Code\\team' || n WHEN n % 4 = 0 THEN 'C:\\app\\teams\\Team ' || n || '\\repo' ELSE '/home/p/.local/share/yawble/teams/Team ' || n || '/repo' END, n % 2 = 0, 'main', 'then' FROM n;");
        // Extra repositories: a picked folder, one cloned from a URL, one cloned from a folder on the computer.
        Run(c, tx, string.Format(N, Teams) + "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, source, created_at) SELECT n, 'picked', '/Users/p/picked' || n, 1, 'main', NULL, 'then' FROM n;");
        Run(c, tx, string.Format(N, Teams) + "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, source, created_at) SELECT n, 'cloned', 'C:\\app\\repos\\Team ' || n || ' - cloned', 1, 'main', 'https://git.example.com/o/r' || n || '.git', 'then' FROM n;");
        Run(c, tx, string.Format(N, Teams) + "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, source, created_at) SELECT n, 'local', '/app/teams/Team ' || n || '/reference/local', 0, 'main', 'D:\\src\\local' || n, 'then' FROM n;");
        Run(c, tx, string.Format(N, Teams * 20) + "INSERT INTO team_folders (team_id, path, access, added_by, added_at) SELECT (n - 1) / 20 + 1, CASE n % 3 WHEN 0 THEN '/data/f' || n WHEN 1 THEN 'C:\\Data\\f' || n ELSE '/Volumes/Disk/f' || n END, 'read', 'p', 'then' FROM n;");
        // Host tasks: an absolute program, one by name (found on PATH) and one in the repository.
        Run(c, tx, string.Format(N, Teams * 10) + "INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at) SELECT (n - 1) / 10 + 1, 'task' || n, 'main', CASE n % 3 WHEN 0 THEN '/usr/bin/tool' || n WHEN 1 THEN 'dotnet' ELSE 'scripts/run' || n || '.ps1' END, '[]', '.', 600, '[]', '[]', 'files', 'then', 'then' FROM n;");
        Run(c, tx, string.Format(N, Teams * 5) + "INSERT INTO triggers (team_id, member_id, name, kind, interval_sec, instruction, created_at, updated_at, watch_root, watch_path, fire_on) SELECT (n - 1) / 5 + 1, ((n - 1) / 5 + 1) * 2, 'watch' || n, 'folder', 60, 'look', 'then', 'then', CASE WHEN n % 2 = 0 THEN 'host' ELSE 'documents' END, CASE WHEN n % 2 = 0 THEN 'C:\\Drop\\in' || n ELSE 'inbox' END, 'any' FROM n;");
        Run(c, tx, string.Format(N, Teams) + "INSERT INTO member_policy (member_id, loosen_json, updated_at) SELECT n * 2, '{\"filesystem\":{\"readonly\":[\"/data/ro' || n || '\"],\"readwrite\":[\"C:\\\\Work\\\\rw' || n || '\",\"~/notes\"]}}', 'then' FROM n;");
        Run(c, tx, string.Format(N, 20_000) + "INSERT INTO code_events (kind, team, member, branch, sha, message, at, recorded_at) SELECT 'commit', 'Team ' || (n % 40 + 1), 'Dev', 'b', printf('%040d', n), 'm', 'then', 'then' FROM n;");
        tx.Commit();
    }

    [Fact]
    public void EveryAbsoluteMachinePath_IsCopiedOnce_AndTheColumnsItCameFromAreUnchanged()
    {
        Fill();
        string[] before;
        using (var c = new SqliteConnection(Cs)) { c.Open(); before = Sources.Select(s => Rows(c, s)).ToArray(); }

        var applied = SchemaMigrator.Migrate(Cs);

        Assert.Contains("0108_team_bindings", applied);
        using var d = new SqliteConnection(Cs);
        d.Open();
        Assert.Equal(before, Sources.Select(s => Rows(d, s)).ToArray());

        string Count(string kind) => Rows(d, $"SELECT count(*) FROM team_bindings WHERE kind = '{kind}'");
        Assert.Equal((Teams / 2).ToString(), Count("main_repo"));              // only the picked ones
        Assert.Equal((Teams * 2).ToString(), Count("extra_repo"));             // picked + local source; the URL one is not a path
        Assert.Equal((Teams * 20).ToString(), Count("team_folder"));
        Assert.Equal(HostProgramCount().ToString(), Count("host_task_program"));
        Assert.Equal((Teams * 5 / 2).ToString(), Count("watch_folder"));
        Assert.Equal((Teams * 3).ToString(), Count("loosen_folder"));          // three folders per member's loosen block
        Assert.Equal(Teams / 2 + Teams * 2 + Teams * 20 + HostProgramCount() + Teams * 5 / 2 + Teams * 3,
            long.Parse(Rows(d, "SELECT count(*) FROM team_bindings")));

        // What a row holds.
        Assert.Equal("C:\\Code\\team1|windows", Rows(d, "SELECT host_path, os FROM team_bindings WHERE team_id = 1 AND kind = 'main_repo'"));
        Assert.Equal("/Users/p/picked1|macos", Rows(d, "SELECT host_path, os FROM team_bindings WHERE team_id = 1 AND kind = 'extra_repo' AND name = 'picked'"));
        Assert.Equal("D:\\src\\local1|windows", Rows(d, "SELECT host_path, os FROM team_bindings WHERE team_id = 1 AND kind = 'extra_repo' AND name = 'local'"));
        Assert.Equal("0", Rows(d, "SELECT count(*) FROM team_bindings WHERE kind = 'extra_repo' AND name = 'cloned'"));
        Assert.Equal("/Volumes/Disk/f2|macos", Rows(d, "SELECT host_path, os FROM team_bindings WHERE kind = 'team_folder' AND name = '/Volumes/Disk/f2'"));
        Assert.Equal("/data/f3|linux", Rows(d, "SELECT host_path, os FROM team_bindings WHERE kind = 'team_folder' AND name = '/data/f3'"));
        Assert.Equal("/usr/bin/tool3|linux", Rows(d, "SELECT host_path, os FROM team_bindings WHERE kind = 'host_task_program' AND name = 'task3'"));
        Assert.Equal("0", Rows(d, "SELECT count(*) FROM team_bindings WHERE kind = 'host_task_program' AND name IN ('task1', 'task2')"));
        Assert.Equal("C:\\Drop\\in2|windows", Rows(d, "SELECT host_path, os FROM team_bindings WHERE kind = 'watch_folder' AND name = 'watch2'"));
        Assert.Equal("C:\\Work\\rw1|windows", Rows(d, "SELECT host_path, os FROM team_bindings WHERE kind = 'loosen_folder' AND name = 'Dev|readwrite|C:\\Work\\rw1'"));
        Assert.Equal("/data/ro1|linux", Rows(d, "SELECT host_path, os FROM team_bindings WHERE kind = 'loosen_folder' AND name = 'Dev|readonly|/data/ro1' AND team_id = 1"));

        // The one reader.
        var team1 = TeamBindings.Read(d, 1);
        Assert.Equal(1 + 2 + 20 + 3 + 2 + 3, team1.Count);
        Assert.Equal("C:\\Code\\team1", TeamBindings.HostPath(d, 1, TeamBindings.MainRepo, "main"));
        Assert.Single(TeamBindings.Read(d, 1, TeamBindings.MainRepo));
        Assert.Null(TeamBindings.HostPath(d, 2, TeamBindings.MainRepo, "main"));
    }

    private static int HostProgramCount() => Enumerable.Range(1, Teams * 10).Count(n => n % 3 == 0);

    [Fact]
    public void ADatabaseWithNoTeamsOrPaths_GetsAnEmptyTable()
    {
        SchemaMigrator.Migrate(Cs);
        using var d = new SqliteConnection(Cs);
        d.Open();
        Assert.Empty(TeamBindings.Read(d, 1));
    }

    [Fact]
    public void ABindingIsReplacedByTheSameKindAndName_AndDiesWithItsTeam()
    {
        SchemaMigrator.Migrate(Cs);
        using var d = new SqliteConnection(Cs);
        d.Open();
        Run(d, null, "PRAGMA foreign_keys=ON;");
        Run(d, null, "INSERT INTO teams (id, name, created_at) VALUES (1, 'A', 't');");
        TeamBindings.Bind(d, null, 1, TeamBindings.MainRepo, "main", "/one");
        TeamBindings.Bind(d, null, 1, TeamBindings.MainRepo, "main", @"C:\two");
        Assert.Equal(@"C:\two", TeamBindings.HostPath(d, 1, TeamBindings.MainRepo, "main"));
        Assert.Equal("windows", TeamBindings.Read(d, 1).Single().Os);
        Run(d, null, "DELETE FROM teams WHERE id = 1;");
        Assert.Empty(TeamBindings.Read(d, 1));
    }

    [Theory]
    [InlineData(@"C:\a\b", "windows")]
    [InlineData("c:/a/b", "windows")]
    [InlineData(@"\\server\share\x", "windows")]
    [InlineData("/Users/a/b", "macos")]
    [InlineData("/Volumes/x", "macos")]
    [InlineData("/home/a", "linux")]
    [InlineData("/usr/bin/git", "linux")]
    public void TheSystemOfAPath_IsReadFromItsShape(string path, string os)
    {
        Assert.True(TeamBindings.IsAbsolute(path));
        Assert.Equal(os, TeamBindings.OsOf(path));
    }

    [Theory]
    [InlineData("dotnet")]
    [InlineData("scripts/run.ps1")]
    [InlineData("")]
    public void ANameOrARelativePath_IsNotAnAbsolutePath(string path) => Assert.False(TeamBindings.IsAbsolute(path));
}
