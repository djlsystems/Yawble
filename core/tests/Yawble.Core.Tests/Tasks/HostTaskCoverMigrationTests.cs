using Microsoft.Data.Sqlite;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Migration 0091: host_tasks.runs_at_once (1 by default; its check was 1 to 8 until migration 0129 widened it to
/// the app's limit, HostTaskRules.MaxRunsAtOnce, 16) and the cover columns of host_task_runs (null for a run
/// nothing covers; covered_relation only 'same' or 'ancestor').
/// </summary>
public class HostTaskCoverMigrationTests
{
    [Fact]
    public void Migration0091_TasksRunOneAtATimeByDefault_RunsAreCoveredByNothing_AndTheChecksHold()
    {
        using var db = new TempDb();
        long team;
        using (var s = db.OpenStore()) team = s.CreateTeam("Alpha");
        var store = new HostTaskStore(db.ConnectionString, TimeProvider.System);
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM schema_migrations WHERE name = '0091_host_task_cover';"));

        // A row written without the column (as every task saved before) runs one at a time.
        Exec(c, $"""
            INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections,
                created_at, updated_at, origin, allowed, confirmed, params)
            SELECT {team}, 'old', 'main', 'dotnet', '[]', '.', 600, '[]', '[]', 'files', 0, '[]', 't', 't', 'person', 1, 1, '[]';
            """);
        var task = store.Task(team, "old")!;
        Assert.Equal(1, task.Def.RunsAtOnce);
        var row = store.Run(store.InsertRun(task, db.Dir, null, null, "abc", "d", "f", "dotnet", null, null))!;
        Assert.Equal((null, null, null, null, null), (row.CoveredByRunId, row.CoveredRelation, row.CoveredCommit, row.CoveringCommit, row.CoverNote));

        foreach (var bad in new[] { "0", "17", "-1" })
            Assert.Throws<SqliteException>(() => Exec(c, $"UPDATE host_tasks SET runs_at_once = {bad};"));
        Exec(c, "UPDATE host_tasks SET runs_at_once = 8;");
        Assert.Equal(8, store.Task(team, "old")!.Def.RunsAtOnce);
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE host_task_runs SET covered_relation = 'other';"));
        Exec(c, "UPDATE host_task_runs SET covered_relation = 'ancestor';");
        Exec(c, "UPDATE host_task_runs SET covered_relation = 'same';");
    }

    /// <summary>
    /// Migration 0129: a database from before it, with programs at 1, 3 and 8, an approval, a needs row and runs (done, queued,
    /// stopped) that point at programs, keeps every row, id and number. Foreign keys still hold, the unique number index and the
    /// numbering trigger still exist, a new program gets the next number, and the column now takes 9 and 16 and refuses 0, 17 and -1.
    /// </summary>
    [Fact]
    public void Migration0129_WidensRunsAtOnceTo16_EveryRowStaysAsItWas_AndTheNumberingStillWorks()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-0129-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False";
        try
        {
            using var c = new SqliteConnection(cs);
            c.Open();
            Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
            foreach (var name in Yawble.Core.Storage.SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0129") < 0))
            {
                using var stream = typeof(Yawble.Core.Storage.SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                var sql = new StreamReader(stream).ReadToEnd();
                Exec(c, sql.Contains(Yawble.Core.Storage.SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                Exec(c, "BEGIN;" + sql + ";COMMIT;");
                Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
            }
            Exec(c, "PRAGMA foreign_keys=ON;");
            Exec(c, """
                INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'then');
                INSERT INTO host_tasks (id, team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections,
                    created_at, updated_at, origin, allowed, confirmed, params, runs_at_once)
                VALUES (11, 1, 'one', 'main', 'dotnet', '["a"]', '.', 600, '[]', '[]', 'files', 0, '[]', 't1', 't1', 'person', 1, 1, '[]', 1),
                       (12, 1, 'three', 'main', 'dotnet', '["b"]', '.', 600, '[]', '[]', 'commit', 1, '[]', 't2', 't2', 'person', 1, 1, '[]', 3),
                       (14, 1, 'eight', 'main', 'dotnet', '["c"]', 'sub', 900, '["X"]', '["src"]', 'files', 0, '[]', 't3', 't3', 'request', 1, 1, '[]', 8);
                INSERT INTO host_task_approvals (task_id, definition_hash, files_hash, definition_json, files_json, commit_sha, approved_by, via, approved_at)
                VALUES (12, 'dh', 'fh', '{}', '[]', 'abc', 'person', 'window', 'then');
                INSERT INTO host_task_needs (task_id, needs_json, waiting, checked_at) VALUES (12, '{"program":"dotnet"}', 'waiting: dotnet', 'then');
                INSERT INTO host_task_runs (id, task_id, team_id, task_name, repo_path, started_at, ended_at, exit_code, state)
                VALUES (21, 11, 1, 'one', 'r', 's1', 'e1', 0, 'done'),
                       (22, 12, 1, 'three', 'r', 's2', NULL, NULL, 'queued'),
                       (23, 14, 1, 'eight', 'r', 's3', 'e3', 1, 'stopped'),
                       (24, NULL, 1, 'gone', 'r', 's4', 'e4', 0, 'done');
                """);
            string[] same = ["host_task_approvals", "host_task_needs", "host_task_runs"];
            const string taskCols = "id, team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections, created_at, updated_at, origin, allowed, confirmed, params, number, runs_at_once";
            string[] Snapshot() => [.. same.Select(t => Dump(c, $"SELECT * FROM {t} ORDER BY 1;")), Dump(c, $"SELECT {taskCols} FROM host_tasks ORDER BY id;")];
            var before = Snapshot();
            Assert.Equal(3L, Scalar(c, "SELECT count(*) FROM host_tasks WHERE number IS NOT NULL;"));
            c.Close();

            Assert.Contains("0129_host_task_runs_at_once_16", Yawble.Core.Storage.SchemaMigrator.Migrate(cs));

            c.Open();
            Exec(c, "PRAGMA foreign_keys=ON;");
            Assert.Equal(before, Snapshot());
            using (var check = c.CreateCommand())
            {
                check.CommandText = "PRAGMA foreign_key_check;";
                using var r = check.ExecuteReader();
                Assert.False(r.Read());
            }
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'ux_host_tasks_team_number';"));
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name = 'tr_host_tasks_number';"));
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM pragma_table_info('host_tasks') WHERE name = 'runs_at_once' AND type = 'INTEGER' AND \"notnull\" = 1 AND dflt_value = '1';"));

            Exec(c, "INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at) SELECT 1, 'new', 'main', 'dotnet', '[]', '.', 600, '[]', '[]', 'files', 't', 't';");
            Assert.Equal(1L, Scalar(c, "SELECT runs_at_once FROM host_tasks WHERE name = 'new';"));
            Assert.Equal(Scalar(c, "SELECT max(number) FROM host_tasks WHERE name <> 'new';") + 1, Scalar(c, "SELECT number FROM host_tasks WHERE name = 'new';"));

            foreach (var ok in new[] { "1", "9", "16" })
            {
                Exec(c, $"UPDATE host_tasks SET runs_at_once = {ok} WHERE name = 'new';");
                Assert.Equal(long.Parse(ok), Scalar(c, "SELECT runs_at_once FROM host_tasks WHERE name = 'new';"));
            }
            foreach (var bad in new[] { "0", "17", "-1" })
                Assert.Throws<SqliteException>(() => Exec(c, $"UPDATE host_tasks SET runs_at_once = {bad} WHERE name = 'new';"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    private static string Dump(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "<null>" : r.GetValue(i).ToString())));
        return string.Join("\n", rows);
    }

    private const string Migration0118 = "0118_host_task_attached_reused";

    /// <summary>
    /// Migration 0118: an ended row still covered by another run (it got that run's result) and not marked reused becomes reused
    /// from the covering run, duration 0, with its input hash and tested commit. A row that ran on its own (cover cleared), a
    /// cancelled covered request (no result), a row already reused and the covering run itself are left as they are; running it
    /// again changes nothing.
    /// </summary>
    [Fact]
    public void Migration0118_AttachedRowsBecomeReusedFromTheCoveringRun_OthersUnchanged_AndRunningItAgainChangesNothing()
    {
        using var db = new TempDb();
        long team;
        using (var s = db.OpenStore()) team = s.CreateTeam("Alpha");
        Assert.Contains(Migration0118, Yawble.Core.Storage.SchemaMigrator.Available);
        var store = new HostTaskStore(db.ConnectionString, TimeProvider.System);
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        Exec(c, $"""
            INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections,
                created_at, updated_at, origin, allowed, confirmed, params)
            SELECT {team}, 'check', 'main', 'dotnet', '[]', '.', 600, '[]', '[]', 'files', 0, '[]', 't', 't', 'person', 1, 1, '[]';
            """);
        var task = store.Task(team, "check")!;
        long Row() => store.InsertRun(task, db.Dir, null, null, "abc", "d", "f", "dotnet", null, null);
        var covering = Row();
        var attached = Row();
        var ownRun = Row();
        var cancelled = Row();
        var other = Row();
        var reused = Row();
        Exec(c, $"""
            UPDATE host_task_runs SET state = 'done', ended_at = 't', exit_code = 0, result = 'passed', duration_ms = 750000, input_hash = 'hash-b', tested_commit = 'bbbb',
                log_path = 'logs/run.log' WHERE id = {covering};
            UPDATE host_task_runs SET state = 'done', ended_at = 't', exit_code = 0, result = 'passed', duration_ms = 760000, input_hash = 'hash-a', tested_commit = 'aaaa',
                log_path = 'logs/run.log', covered_by_run_id = {covering}, covered_relation = 'ancestor', covered_commit = 'aaaa', covering_commit = 'bbbb' WHERE id = {attached};
            UPDATE host_task_runs SET state = 'done', ended_at = 't', exit_code = 1, result = 'failed', duration_ms = 5000, input_hash = 'hash-a', tested_commit = 'aaaa',
                cover_note = 'run 1 failed, so aaaa runs on its own as run 3' WHERE id = {ownRun};
            UPDATE host_task_runs SET state = 'not-run', ended_at = 't', covered_by_run_id = {covering}, covered_relation = 'same' WHERE id = {cancelled};
            UPDATE host_task_runs SET state = 'done', ended_at = 't', exit_code = 0, result = 'passed', duration_ms = 9000, input_hash = 'hash-c', tested_commit = 'cccc' WHERE id = {other};
            UPDATE host_task_runs SET state = 'done', ended_at = 't', exit_code = 0, result = 'passed', duration_ms = 0, input_hash = 'hash-c', tested_commit = 'cccc',
                reused = 1, reused_from = {other}, covered_by_run_id = {other}, covered_relation = 'same' WHERE id = {reused};
            """);
        TaskRunRow[] Before() => [.. new[] { covering, ownRun, cancelled, other, reused }.Select(id => store.Run(id)!)];
        var before = Before();

        for (var pass = 0; pass < 2; pass++)
        {
            Exec(c, $"DELETE FROM schema_migrations WHERE name = '{Migration0118}';");
            Assert.Contains(Migration0118, Yawble.Core.Storage.SchemaMigrator.Migrate(db.ConnectionString));

            var row = store.Run(attached)!;
            Assert.True(row.Reused);
            Assert.Equal(covering, row.ReusedFrom);
            Assert.Equal(0, row.DurationMs);
            Assert.Equal(("hash-b", "bbbb"), (row.InputHash, row.TestedCommit));
            Assert.Equal(("passed", 0, covering, "ancestor"), (row.Result, row.ExitCode, row.CoveredByRunId, row.CoveredRelation));
            Assert.Equal(before, Before()); // every other row is as it was
        }
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
