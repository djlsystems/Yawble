using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests;

/// <summary>
/// 0106: the six shown kinds (cards, deliverables, bus runs, messages, host-task runs, script runs) are numbered per team.
/// The backfill is checked on a database made as it was at 0105 (the 0106 columns, triggers and tables taken away from a
/// migrated one), then migrated; new rows are checked against the counters.
/// </summary>
public class TeamRowNumbersTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-num-").FullName;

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

    private static readonly string[] NumberedTables = ["board_cards", "deliverable_heads", "runs", "messages", "host_task_runs", "script_runs"];

    /// <summary>A migrated database taken back to how 0105 left it: no 0106 columns, indexes, triggers, tables or record.</summary>
    private string DatabaseAt0105(string name)
    {
        var cs = Cs(name);
        SchemaMigrator.Migrate(cs);
        using var c = Open(cs);
        TeamHiddenRowNumbersTests.RollBackTo0106(c);
        foreach (var trigger in new[] { "board_cards", "runs", "host_task_runs", "script_runs", "messages", "deliverable_heads" })
            Run(c, $"DROP TRIGGER tr_{trigger}_number;");
        foreach (var table in NumberedTables) Run(c, $"DROP INDEX ux_{table}_team_number;");
        Run(c, "DROP TABLE team_counters;");
        Run(c, "DROP TABLE number_aliases;");
        foreach (var table in NumberedTables) Run(c, $"ALTER TABLE {table} DROP COLUMN number;");
        foreach (var table in new[] { "deliverable_heads", "runs", "messages", "script_runs" }) Run(c, $"ALTER TABLE {table} DROP COLUMN team_id;");
        Run(c, "DELETE FROM schema_migrations WHERE name = '0106_team_row_numbers';");
        return cs;
    }

    /// <summary>Teams Alpha (named in lower case in sources) and beta, a manager and a member, and <paramref name="messages"/> messages.</summary>
    private static void Fill(SqliteConnection c, int messages)
    {
        using var tx = c.BeginTransaction();
        Run(c, "INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 't'), (2, 'beta', 't');");
        Run(c, "INSERT INTO members (id, team_id, name, role, created_at) VALUES (1, 1, 'Manager', 'manager', 't'), (2, 2, 'Ann', 'member', 't');");
        // i % 5: 0 a person's message, 1 the Alpha manager (source in capitals), 2 beta's member, 3 the person telling beta's member,
        // 4 a source whose team does not exist. A deliverable is 20 messages; its first is the Alpha manager's.
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO messages (seq, type, payload, source, correlation_id, causation_seq, depth, occurred_at)
            SELECT i, CASE i % 5 WHEN 3 THEN 'agent.instruction.BETA/Ann' ELSE 'progress' END, '{}',
                   CASE i % 5 WHEN 0 THEN 'person' WHEN 1 THEN 'ALPHA/Manager' WHEN 2 THEN 'beta/Ann' WHEN 3 THEN 'person' ELSE 'Ghost/x' END,
                   i - ((i - 1) % 20), NULL, 0, '2026-01-01T00:00:00Z' FROM s;
            """, ("$n", messages));
        Run(c, """
            INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq)
            SELECT seq, 't', 't', 20, seq + 19 FROM messages WHERE (seq - 1) % 20 = 0;
            """);
        // A deliverable whose first message names no team: its owner is the team of its first message that does.
        var a = messages + 1;
        Run(c, $"INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES ({a}, 'progress', '{{}}', 'person', {a}, 0, 't'), ({a + 1}, 'progress', '{{}}', 'beta/Ann', {a}, 1, 't');");
        Run(c, $"INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq) VALUES ({a}, 't', 't', 2, {a + 1});");
        Run(c, "INSERT INTO scripts (id, key, name, description, created_at, updated_at) VALUES (1, 'k', 'n', '', 't', 't');");
        Run(c, "INSERT INTO script_uses (id, script_id, team_id, member_id, created_at) VALUES (1, 1, 1, 1, 't'), (2, 1, 2, 2, 't');");
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO runs (id, member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at)
            SELECT i, 1 + i % 2, i, 1, 1, 1, 'completed', 't', 't' FROM s;
            """, ("$n", Math.Max(2, messages / 4)));
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO host_task_runs (id, team_id, task_name, repo_path, started_at, state) SELECT i, 1 + i % 2, 't', 'p', 't', 'done' FROM s;
            """, ("$n", Math.Max(2, messages / 10)));
        Run(c, """
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < $n)
            INSERT INTO script_runs (id, use_id, started_by, status, started_at) SELECT i, 1 + i % 2, 'person', 'succeeded', 't' FROM s;
            """, ("$n", Math.Max(2, messages / 10)));
        Run(c, """
            INSERT INTO board_cards (id, team, team_id, member, item, title, body, status, lane, created_at, updated_at) VALUES
            (1, 'alpha', 1, '', NULL, 'a', '', 'queued', 'todo', 't', 't'), (2, 'BETA', 2, '', NULL, 'b', '', 'queued', 'todo', 't', 't'),
            (3, 'Gone', NULL, '', NULL, 'c', '', 'queued', 'todo', 't', 't');
            """);
        tx.Commit();
    }

    [Fact]
    public void TheBackfillKeepsTodaysIds_ByTeam_AndSetsTheCounters()
    {
        var cs = DatabaseAt0105("a.db");
        using (var c = Open(cs)) Fill(c, 40);
        SchemaMigrator.Migrate(cs);
        using var d = Open(cs);

        // Messages: the source's team (any letter case), else the instruction's addressee, else none; the number is the seq.
        Assert.Equal(1, One(d, "SELECT team_id FROM messages WHERE seq = 1"));   // ALPHA/Manager
        Assert.Equal(2, One(d, "SELECT team_id FROM messages WHERE seq = 2"));   // beta/Ann
        Assert.Equal(2, One(d, "SELECT team_id FROM messages WHERE seq = 3"));   // person -> agent.instruction.BETA/Ann
        Assert.Null(One(d, "SELECT team_id FROM messages WHERE seq = 4"));       // Ghost/x
        Assert.Null(One(d, "SELECT team_id FROM messages WHERE seq = 5"));       // person
        Assert.Equal(1, One(d, "SELECT count(*) FROM messages WHERE number = seq AND seq = 5"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM messages WHERE number IS NOT seq"));

        // The same team as deliverable_teams reads it: the prefix of the source, lower-cased, matched to the team's name.
        Assert.Equal(0, One(d, """
            SELECT count(*) FROM messages m WHERE instr(m.source, '/') > 1
              AND m.team_id IS NOT (SELECT t.id FROM teams t WHERE lower(t.name) = lower(substr(m.source, 1, instr(m.source, '/') - 1)))
            """));

        // Deliverables: the team of the first message that has one, number = id.
        Assert.Equal(1, One(d, "SELECT team_id FROM deliverable_heads WHERE id = 1"));
        Assert.Equal(1, One(d, "SELECT team_id FROM deliverable_heads WHERE id = 21"));
        Assert.Equal(2, One(d, "SELECT team_id FROM deliverable_heads WHERE id = 41"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM deliverable_heads WHERE number IS NOT id"));

        Assert.Equal(1, One(d, "SELECT team_id FROM runs WHERE id = 2"));
        Assert.Equal(2, One(d, "SELECT team_id FROM runs WHERE id = 1"));
        Assert.Equal(1, One(d, "SELECT team_id FROM script_runs WHERE id = 2"));
        Assert.Equal(1, One(d, "SELECT team_id FROM host_task_runs WHERE id = 2"));
        Assert.Equal(3, One(d, "SELECT number FROM board_cards WHERE id = 3"));
        Assert.Null(One(d, "SELECT team_id FROM board_cards WHERE id = 3"));

        // The counters: the highest number plus one; legacy_below the same; every team has every kind.
        Assert.Equal(12, One(d, "SELECT count(*) FROM team_counters WHERE kind IN ('card', 'deliverable', 'run', 'message', 'host_task_run', 'script_run')"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM team_counters WHERE legacy_below <> next_number"));
        Assert.Equal(37, One(d, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'message'"));
        Assert.Equal(43, One(d, "SELECT next_number FROM team_counters WHERE team_id = 2 AND kind = 'message'"));
        Assert.Equal(22, One(d, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'deliverable'"));
        Assert.Equal(42, One(d, "SELECT next_number FROM team_counters WHERE team_id = 2 AND kind = 'deliverable'"));
        Assert.Equal(2, One(d, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'card'"));
        Assert.Equal(3, One(d, "SELECT next_number FROM team_counters WHERE team_id = 2 AND kind = 'card'"));
        Assert.Equal(0, One(d, "SELECT count(*) FROM number_aliases"));
    }

    [Fact]
    public void NewRowsTakeTheNextNumber_PerTeam_AfterTheBackfill_AndAGivenIdDoesNotMatter()
    {
        var cs = DatabaseAt0105("b.db");
        using (var c = Open(cs)) Fill(c, 40);
        SchemaMigrator.Migrate(cs);
        using var d = Open(cs);

        Run(d, "INSERT INTO board_cards (team, team_id, member, title, body, status, lane, created_at, updated_at) VALUES ('beta', 2, '', 'n', '', 'queued', 'todo', 't', 't');");
        // A card written by name alone (a statement from before 0099 knew team_id) is the named team's.
        Run(d, "INSERT INTO board_cards (team, member, title, body, status, lane, created_at, updated_at) VALUES ('ALPHA', '', 'n', '', 'queued', 'todo', 't', 't');");
        Assert.Equal(3, One(d, "SELECT number FROM board_cards WHERE title = 'n' AND team_id = 2"));
        Assert.Equal(2, One(d, "SELECT number FROM board_cards WHERE title = 'n' AND team_id = 1"));
        Assert.Equal(4, One(d, "SELECT next_number FROM team_counters WHERE team_id = 2 AND kind = 'card'"));

        Run(d, "INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES (2, 1, 1, 1, 1, 'running', 't', 't');");
        Assert.Equal(2, One(d, "SELECT team_id FROM runs ORDER BY id DESC LIMIT 1"));
        Assert.Equal(10, One(d, "SELECT number FROM runs ORDER BY id DESC LIMIT 1")); // beta's runs 1, 3, 5, 7, 9 came first
        Run(d, "INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, state) VALUES (2, 't', 'p', 't', 'running');");
        Assert.Equal(4, One(d, "SELECT number FROM host_task_runs ORDER BY id DESC LIMIT 1"));
        Run(d, "INSERT INTO script_runs (use_id, started_by, status, started_at) VALUES (2, 'person', 'running', 't');");
        Assert.Equal(2, One(d, "SELECT team_id FROM script_runs ORDER BY id DESC LIMIT 1"));
        Assert.Equal(4, One(d, "SELECT number FROM script_runs ORDER BY id DESC LIMIT 1"));
    }

    [Fact]
    public void ANumberIsTakenInTheInsertsTransaction_AndNeverReused()
    {
        using var db = new TempDb().WithTeams("Alpha");
        using var c = Open(db.ConnectionString);
        Run(c, "INSERT INTO members (id, team_id, name, role, created_at) VALUES (1, 1, 'Manager', 'manager', 't');");
        Run(c, "INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES (1, 'x', '{}', 'person', 1, 0, 't');");
        const string insert = "INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES (1, 1, 1, 1, 1, 'running', 't', 't');";

        Run(c, insert);
        Run(c, insert);
        using (var tx = c.BeginTransaction())
        {
            Run(c, insert);
            Assert.Equal(3, One(c, "SELECT max(number) FROM runs"));
            tx.Rollback();
        }
        Assert.Equal(3, One(c, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'run'"));
        Run(c, "DELETE FROM runs WHERE number = 2;");
        Run(c, insert);
        Run(c, "DELETE FROM runs WHERE number = 3;");
        Run(c, insert);
        Assert.Equal("1,4", string.Join(",", Numbers(c, "runs")));
        Assert.Equal(5, One(c, "SELECT next_number FROM team_counters WHERE team_id = 1 AND kind = 'run'"));
        Assert.Equal(1, One(c, "SELECT legacy_below FROM team_counters WHERE team_id = 1 AND kind = 'run'"));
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
    public void TheBusNumbersMessagesAndDeliverables_PerTeam_ThroughTheStore()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        var alpha = store.CreateTeam("Alpha");
        var beta = store.CreateTeam("beta");
        store.AddMember(alpha, "Manager", MemberRole.Manager);
        store.AddMember(beta, "Ann", MemberRole.Member);

        var m1 = store.Append(new NewMessage("progress", "{}", "alpha/Manager"));                          // Alpha's deliverable 1, message 1
        var m2 = store.Append(new NewMessage("progress", "{}", "BETA/Ann", m1.Seq));                       // beta's message 1, in Alpha's deliverable
        var m3 = store.Append(new NewMessage("progress", "{}", "person"));                                 // no team: a deliverable of nobody for now
        var m4 = store.Append(new NewMessage("agent.instruction.beta/Ann", "{}", "person", m3.Seq));       // beta's message 2 and its first: owns it
        var m5 = store.Append(new NewMessage("progress", "{}", "alpha/Manager"));                          // Alpha's deliverable 2, message 2

        using var c = Open(db.ConnectionString);
        long? Num(long seq) => One(c, $"SELECT number FROM messages WHERE seq = {seq}");
        long? Team(long seq) => One(c, $"SELECT team_id FROM messages WHERE seq = {seq}");
        Assert.Equal("1,1,-,2,2", string.Join(",", new[] { m1, m2, m3, m4, m5 }.Select(m => Num(m.Seq)?.ToString() ?? "-")));
        Assert.Equal($"{alpha},{beta},-,{beta},{alpha}", string.Join(",", new[] { m1, m2, m3, m4, m5 }.Select(m => Team(m.Seq)?.ToString() ?? "-")));
        Assert.Equal(alpha, One(c, $"SELECT team_id FROM deliverable_heads WHERE id = {m1.Seq}"));
        Assert.Equal(1, One(c, $"SELECT number FROM deliverable_heads WHERE id = {m1.Seq}"));
        Assert.Equal(beta, One(c, $"SELECT team_id FROM deliverable_heads WHERE id = {m3.Seq}"));
        Assert.Equal(1, One(c, $"SELECT number FROM deliverable_heads WHERE id = {m3.Seq}"));
        Assert.Equal(alpha, One(c, $"SELECT team_id FROM deliverable_heads WHERE id = {m5.Seq}"));
        Assert.Equal(2, One(c, $"SELECT number FROM deliverable_heads WHERE id = {m5.Seq}"));
        Assert.Equal(3, One(c, $"SELECT next_number FROM team_counters WHERE team_id = {alpha} AND kind = 'message'"));
        Assert.Equal(3, One(c, $"SELECT next_number FROM team_counters WHERE team_id = {beta} AND kind = 'message'"));
        Assert.Equal(3, One(c, $"SELECT next_number FROM team_counters WHERE team_id = {alpha} AND kind = 'deliverable'"));
        Assert.Equal(2, One(c, $"SELECT next_number FROM team_counters WHERE team_id = {beta} AND kind = 'deliverable'"));
    }

    [Fact]
    public void TheMigrationOnADatabaseOfComparableSizeIsConsistent_AndItsTimeIsReported()
    {
        var cs = DatabaseAt0105("big.db");
        using (var c = Open(cs)) Fill(c, 200_000);
        var watch = Stopwatch.StartNew();
        SchemaMigrator.Migrate(cs);
        watch.Stop();
        TestContext.Current.SendDiagnosticMessage($"0106 on 200000 messages, 50000 runs, 20000 host-task and script runs: {watch.Elapsed.TotalSeconds:F2} s");
        using var d = Open(cs);
        foreach (var table in NumberedTables)
        {
            Assert.Equal(0, One(d, $"SELECT count(*) FROM {table} WHERE number IS NULL"));
            Assert.Equal(0, One(d, $"SELECT count(*) FROM {table} WHERE number IS NOT {(table == "messages" ? "seq" : "id")}"));
        }
        Assert.Equal(0, One(d, """
            SELECT count(*) FROM team_counters c WHERE c.kind = 'message'
              AND c.next_number <> 1 + coalesce((SELECT max(number) FROM messages WHERE team_id = c.team_id), 0)
            """));
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(2), $"the migration took {watch.Elapsed}");
    }
}
