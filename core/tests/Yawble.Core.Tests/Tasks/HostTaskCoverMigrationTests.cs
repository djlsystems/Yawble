using Microsoft.Data.Sqlite;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Migration 0091: host_tasks.runs_at_once (1 by default; the column's own check is 1 to 8, which no later migration widens,
/// while the app's limit, HostTaskRules.MaxRunsAtOnce, is 16) and the cover columns of host_task_runs (null for a run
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

        foreach (var bad in new[] { "0", "9", "-1" })
            Assert.Throws<SqliteException>(() => Exec(c, $"UPDATE host_tasks SET runs_at_once = {bad};"));
        Exec(c, "UPDATE host_tasks SET runs_at_once = 8;");
        Assert.Equal(8, store.Task(team, "old")!.Def.RunsAtOnce);
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE host_task_runs SET covered_relation = 'other';"));
        Exec(c, "UPDATE host_task_runs SET covered_relation = 'ancestor';");
        Exec(c, "UPDATE host_task_runs SET covered_relation = 'same';");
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
