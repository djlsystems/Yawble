using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests;

/// <summary>
/// 0107: the 30 kinds people never see are numbered per team. The backfill is checked on a database made as it was at 0106
/// (the 0107 columns, indexes and triggers taken away from a migrated one), then migrated; new rows are checked against
/// the counters.
/// </summary>
public class TeamHiddenRowNumbersTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-hid-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Cs(string name) => $"Data Source={Path.Combine(_dir, name)};Pooling=False";

    private static SqliteConnection Open(string cs)
    {
        var c = new SqliteConnection(cs);
        c.Open();
        return c;
    }

    private static void Run(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static long? One(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is long v ? v : null;
    }

    /// <summary>The 30 tables 0107 numbers.</summary>
    internal static readonly string[] HiddenTables =
    [
        "members", "team_repos", "team_extra_repos", "team_folders", "team_network_allows", "team_approvals", "team_repo_hosts",
        "team_repo_pull_requests", "team_sync_conflicts", "triggers", "watches", "host_tasks", "integration_asks", "network_asks",
        "email_send_policies", "email_sends", "tool_asks", "folder_asks", "script_uses", "script_proposals", "code_events",
        "integration_calls", "concierge_watches", "skills", "integration_rules", "integration_choices", "mcp_rules", "mcp_choices",
        "api_rules", "api_choices",
    ];

    /// <summary>Takes what 0107 added away from a migrated database: it is as 0106 left it.</summary>
    internal static void RollBackTo0106(SqliteConnection c)
    {
        foreach (var t in HiddenTables) Run(c, $"DROP TRIGGER tr_{t}_number;");
        foreach (var t in HiddenTables) Run(c, $"DROP INDEX ux_{t}_team_number;");
        foreach (var t in HiddenTables) Run(c, $"ALTER TABLE {t} DROP COLUMN number;");
        Run(c, "DELETE FROM team_counters WHERE kind NOT IN ('card', 'deliverable', 'run', 'message', 'host_task_run', 'script_run');");
        Run(c, "DELETE FROM schema_migrations WHERE name = '0107_team_row_numbers_hidden';");
    }

    private string DatabaseAt0106(string name)
    {
        var cs = Cs(name);
        SchemaMigrator.Migrate(cs);
        using var c = Open(cs);
        RollBackTo0106(c);
        return cs;
    }

    private static void Fill(SqliteConnection c, int events)
    {
        using var tx = c.BeginTransaction();
        Run(c, "INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 't'), (2, 'beta', 't'), (3, 'Empty', 't');");
        Run(c, "INSERT INTO members (id, team_id, name, role, created_at) VALUES (1, 1, 'Manager', 'manager', 't'), (2, 2, 'Ann', 'member', 't'), (5, 2, 'Bob', 'member', 't');");
        Run(c, "INSERT INTO team_approvals (id, team_id, text, created_at) VALUES (1, 1, 'a', 't'), (2, 2, 'b', 't'), (3, 1, 'c', 't');");
        Run(c, "INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES (2, 'p', 1, 'main', 't');");
        Run(c, "INSERT INTO team_folders (team_id, path, access, added_by, added_at) VALUES (1, 'x', 'read', 'p', 't'), (1, 'y', 'read', 'p', 't'), (2, 'x', 'read', 'p', 't');");
        Run(c, "INSERT INTO skills (id, name, description, roles, body, team_id, updated_at) VALUES (1, 's', '', 'any', '', NULL, 't'), (2, 's', '', 'any', '', 1, 't'), (3, 't', '', 'any', '', 1, 't');");
        // Written by team name alone, in any letter case; a name with no team stays without one.
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO code_events (kind, team, branch, sha, at, recorded_at)
            SELECT 'commit', CASE i % 3 WHEN 0 THEN 'ALPHA' WHEN 1 THEN 'Beta' ELSE 'Gone' END, 'b', 's' || i, 't', 't' FROM s;
            """, ("$n", events));
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO integration_calls (at, integration, team, args, decision, team_id)
            SELECT 't', 'gh', 'alpha', '', 'allow', CASE WHEN i % 2 = 0 THEN 1 ELSE NULL END FROM s;
            """, ("$n", events));
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO network_asks (at, team_id, member, host, last_seen) SELECT 't', 1 + i % 2, 'm', 'h' || i, 't' FROM s;
            """, ("$n", Math.Max(2, events / 4)));
        tx.Commit();
    }

    [Fact]
    public void TheBackfillKeepsTodaysIds_ByTeam_AndSetsTheCounters()
    {
        var cs = DatabaseAt0106("a.db");
        using (var c = Open(cs)) Fill(c, 30);
        SchemaMigrator.Migrate(cs);
        using var d = Open(cs);

        Assert.Equal(0, One(d, "SELECT count(*) FROM members WHERE number IS NOT id"));
        Assert.Equal(5, One(d, "SELECT number FROM members WHERE name = 'Bob'"));
        Assert.Equal(2, One(d, "SELECT number FROM team_repos")); // keyed by the team: its team id
        Assert.Equal(0, One(d, "SELECT count(*) FROM team_folders WHERE number IS NOT rowid"));

        // A row written by team name gets the team (any letter case), or stays without one.
        Assert.Equal(10, One(d, "SELECT count(*) FROM code_events WHERE team_id = 1"));
        Assert.Equal(10, One(d, "SELECT count(*) FROM code_events WHERE team_id = 2"));
        Assert.Equal(10, One(d, "SELECT count(*) FROM code_events WHERE team_id IS NULL"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM code_events WHERE number IS NOT id"));
        // integration_calls already had a team_id on every other row; the others are filled from their name.
        Assert.Equal(30, One(d, "SELECT count(*) FROM integration_calls WHERE team_id = 1"));

        // A row with no team applies to every team: no key of a team, number = id.
        Assert.Equal(1, One(d, "SELECT number FROM skills WHERE team_id IS NULL"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM skills WHERE number IS NOT id"));

        // Counters: every team has every one of the 30 kinds (the teams were added after 0106, so it made none for them);
        // highest + 1; legacy_below the same.
        Assert.Equal(3 * 30, One(d, "SELECT count(*) FROM team_counters"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM team_counters WHERE legacy_below <> next_number"));
        Assert.Equal(6, One(d, "SELECT next_number FROM team_counters WHERE team_id = 2 AND kind = 'members'"));
        Assert.Equal(4, One(d, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'team_approvals'"));
        Assert.Equal(1, One(d, "SELECT next_number FROM team_counters WHERE team_id = 3 AND kind = 'members'"));
        // The skills of no team are not counted for any team.
        Assert.Equal(4, One(d, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'skills'"));
        Assert.Equal(1, One(d, "SELECT next_number FROM team_counters WHERE team_id = 2 AND kind = 'skills'"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM number_aliases"));
        // The counters table now takes any kind: a message counter can still be written.
        Run(d, "INSERT INTO team_counters (team_id, kind, next_number, legacy_below) VALUES (1, 'message', 1, 1);");
    }

    [Fact]
    public void NewRowsTakeTheNextNumber_PerTeam_AfterTheBackfill()
    {
        var cs = DatabaseAt0106("b.db");
        using (var c = Open(cs)) Fill(c, 30);
        SchemaMigrator.Migrate(cs);
        using var d = Open(cs);

        Run(d, "INSERT INTO members (team_id, name, role, created_at) VALUES (2, 'Cy', 'member', 't');");
        Run(d, "INSERT INTO members (team_id, name, role, created_at) VALUES (1, 'Di', 'member', 't');");
        Assert.Equal(6, One(d, "SELECT number FROM members WHERE name = 'Cy'"));
        Assert.Equal(2, One(d, "SELECT number FROM members WHERE name = 'Di'"));

        // A team created later gets its counter with its first row.
        Run(d, "INSERT INTO teams (id, name, created_at) VALUES (9, 'Late', 't');");
        Run(d, "INSERT INTO team_approvals (team_id, text, created_at) VALUES (9, 'x', 't');");
        Assert.Equal(1, One(d, "SELECT number FROM team_approvals WHERE team_id = 9"));

        // Written by team name alone: the team is the named one, in any letter case.
        Run(d, "INSERT INTO code_events (kind, team, branch, sha, at, recorded_at) VALUES ('commit', 'BETA', 'b', 's', 't', 't');");
        Assert.Equal(2, One(d, "SELECT team_id FROM code_events ORDER BY id DESC LIMIT 1"));
        Assert.Equal(29, One(d, "SELECT number FROM code_events ORDER BY id DESC LIMIT 1")); // beta's events were ids 1, 4 ... 28
        Run(d, "INSERT INTO code_events (kind, team, branch, sha, at, recorded_at) VALUES ('commit', 'nobody', 'b', 's', 't', 't');");
        Assert.Null(One(d, "SELECT number FROM code_events ORDER BY id DESC LIMIT 1"));
        Assert.Null(One(d, "SELECT team_id FROM code_events ORDER BY id DESC LIMIT 1"));

        // A rule of no team has no number; a team's rule takes the team's next.
        Run(d, "INSERT INTO skills (name, description, roles, body, team_id, updated_at) VALUES ('n', '', 'any', '', NULL, 't');");
        Assert.Null(One(d, "SELECT number FROM skills ORDER BY id DESC LIMIT 1"));
        Run(d, "INSERT INTO skills (name, description, roles, body, team_id, updated_at) VALUES ('n', '', 'any', '', 1, 't');");
        Assert.Equal(4, One(d, "SELECT number FROM skills ORDER BY id DESC LIMIT 1"));

        // A table keyed by a name: the row's place is not its number.
        Run(d, "INSERT INTO team_folders (team_id, path, access, added_by, added_at) VALUES (1, 'z', 'read', 'p', 't');");
        Assert.Equal(3, One(d, "SELECT number FROM team_folders WHERE path = 'z'"));
    }

    [Fact]
    public void ANumberIsTakenInTheInsertsTransaction_AndNeverReused()
    {
        using var db = new TempDb().WithTeams("Alpha");
        using var c = Open(db.ConnectionString);
        const string insert = "INSERT INTO team_approvals (team_id, text, created_at) VALUES (1, 'x', 't');";
        Run(c, insert);
        Run(c, insert);
        using (var tx = c.BeginTransaction())
        {
            Run(c, insert);
            Assert.Equal(3, One(c, "SELECT max(number) FROM team_approvals"));
            tx.Rollback();
        }
        Assert.Equal(3, One(c, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'team_approvals'"));
        Run(c, "DELETE FROM team_approvals WHERE number = 2;");
        Run(c, insert);
        Run(c, "DELETE FROM team_approvals WHERE number = 3;");
        Run(c, insert);
        Assert.Equal("1,4", string.Join(",", Numbers(c, "team_approvals")));
        Assert.Equal(5, One(c, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'team_approvals'"));
        Assert.Equal(1, One(c, "SELECT legacy_below FROM team_counters WHERE team_id = 1 AND kind = 'team_approvals'"));
    }

    private static List<long> Numbers(SqliteConnection c, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT number FROM {table} ORDER BY number";
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    [Fact]
    public void EveryTableTheRegistryCallsOwnHasANumber_AndTheseAreThe30()
    {
        var own = TeamDataRegistry.Tables.Where(t => t.RowKey is TeamRowKey.Own or TeamRowKey.OwnTeamRows).Select(t => t.Name).Order(StringComparer.Ordinal);
        Assert.Equal(HiddenTables.Order(StringComparer.Ordinal), own);
        Assert.Equal(30, HiddenTables.Length);
    }

    [Fact]
    public void TheMigrationOnADatabaseOfComparableSizeIsConsistent_AndItsTimeIsReported()
    {
        var cs = DatabaseAt0106("big.db");
        using (var c = Open(cs)) Fill(c, 400_000);
        var watch = Stopwatch.StartNew();
        SchemaMigrator.Migrate(cs);
        watch.Stop();
        TestContext.Current.SendDiagnosticMessage($"0107 on 400000 code events, 400000 integration calls, 100000 network asks: {watch.Elapsed.TotalSeconds:F2} s");
        using var d = Open(cs);
        foreach (var table in new[] { "code_events", "integration_calls", "network_asks", "members", "team_approvals" })
            Assert.Equal(0, One(d, $"SELECT count(*) FROM {table} WHERE number IS NOT rowid"));
        Assert.Equal(0, One(d, """
            SELECT count(*) FROM team_counters c WHERE c.kind = 'code_events'
              AND c.next_number <> 1 + coalesce((SELECT max(number) FROM code_events WHERE team_id = c.team_id), 0)
            """));
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(2), $"the migration took {watch.Elapsed}");
    }
}
