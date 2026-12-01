using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Where the "Pull requests" setting is kept: "auto" is the absence of a row (so a team that never touched the setting
/// has none), and migration 0077, which rebuilds deliverable_pull_requests to allow the 'direct' state, keeps every row
/// already there.
/// </summary>
public class PullRequestsNeverStorageTests
{
    private const string Migration = "0077_repo_pull_requests";

    [Fact]
    public void Auto_StoresNoRow_NeverStoresOne_AndSettingBackToAutoRemovesIt()
    {
        using var f = new TeamsFixture();
        var (manager, _, _) = f.Team();

        f.Repos.SetPullRequestMode(manager.TeamId, null, RepoPullRequests.Auto);
        Assert.Equal(0, Count(f.Db.ConnectionString, manager.TeamId));

        f.Repos.SetPullRequestMode(manager.TeamId, "MAIN", RepoPullRequests.Never);
        Assert.Equal(1, Count(f.Db.ConnectionString, manager.TeamId));
        f.Repos.SetPullRequestMode(manager.TeamId, null, " Never ");
        Assert.Equal(1, Count(f.Db.ConnectionString, manager.TeamId));

        f.Repos.SetPullRequestMode(manager.TeamId, "main", "AUTO");
        Assert.Equal(0, Count(f.Db.ConnectionString, manager.TeamId));
        Assert.False(f.Repos.NoPullRequests(manager.TeamId, null));
    }

    [Fact]
    public void Migration0077_KeepsEveryDeliverablePullRequestRow_AndThenAcceptsDirect()
    {
        using var db = new TempDb();
        string[] before =
        [
            "1|7|main|team/alpha|trunk|opened|https://github.com/example/service/pull/12||2026-11-29T10:00:00Z",
            "1|7|site|team/alpha|main|none||the branch adds nothing to main|2026-11-29T10:00:01Z",
            "2|7|main|team/alpha|trunk|existing|https://github.com/example/service/pull/7||2026-11-29T11:00:00Z",
            "3|8|main|team/beta|main|none||gh refused: HTTP 401|2026-11-29T12:00:00Z",
        ];
        using (var c = new SqliteConnection(db.ConnectionString))
        {
            c.Open();
            // Back to the 0076 shape, with rows in it.
            Exec(c, "DROP TABLE team_repo_pull_requests; DROP TABLE deliverable_pull_requests;");
            Exec(c, ReadMigration("0076_deliverable_pull_requests"));
            Exec(c, $"DELETE FROM schema_migrations WHERE name = '{Migration}';");
            Exec(c, """
                INSERT INTO deliverable_pull_requests (deliverable, team_id, repo, head, base, state, url, reason, at) VALUES
                    (1, 7, 'main', 'team/alpha', 'trunk', 'opened', 'https://github.com/example/service/pull/12', NULL, '2026-11-29T10:00:00Z'),
                    (1, 7, 'site', 'team/alpha', 'main', 'none', NULL, 'the branch adds nothing to main', '2026-11-29T10:00:01Z'),
                    (2, 7, 'main', 'team/alpha', 'trunk', 'existing', 'https://github.com/example/service/pull/7', NULL, '2026-11-29T11:00:00Z'),
                    (3, 8, 'main', 'team/beta', 'main', 'none', NULL, 'gh refused: HTTP 401', '2026-11-29T12:00:00Z');
                """);
            Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO deliverable_pull_requests (deliverable, team_id, repo, head, base, state, at) " +
                                                         "VALUES (4, 7, 'main', 'team/alpha', 'trunk', 'direct', 't');"));
        }

        Assert.Contains(Migration, SchemaMigrator.Migrate(db.ConnectionString));

        using (var c = new SqliteConnection(db.ConnectionString))
        {
            c.Open();
            Assert.Equal(before, Rows(c));
            Exec(c, "INSERT INTO deliverable_pull_requests (deliverable, team_id, repo, head, base, state, reason, at) " +
                    "VALUES (4, 7, 'main', 'team/alpha', 'trunk', 'direct', 'only on team/alpha, trunk not updated', 't');");
            Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO deliverable_pull_requests (deliverable, team_id, repo, head, base, state, at) " +
                                                         "VALUES (5, 7, 'main', 'team/alpha', 'trunk', 'merged', 't');"));
            Assert.Equal(0, Convert.ToInt64(Scalar(c, "SELECT count(*) FROM team_repo_pull_requests;")));
        }
    }

    private static long Count(string cs, long teamId)
    {
        using var c = new SqliteConnection(cs);
        c.Open();
        return Convert.ToInt64(Scalar(c, $"SELECT count(*) FROM team_repo_pull_requests WHERE team_id = {teamId};"));
    }

    private static List<string> Rows(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT deliverable || '|' || team_id || '|' || repo || '|' || head || '|' || base || '|' || state || '|' || " +
                          "ifnull(url, '') || '|' || ifnull(reason, '') || '|' || at FROM deliverable_pull_requests ORDER BY deliverable, repo;";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static string ReadMigration(string name)
    {
        using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
        return new StreamReader(stream).ReadToEnd();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
