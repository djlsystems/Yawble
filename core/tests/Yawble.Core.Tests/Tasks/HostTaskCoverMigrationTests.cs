using Microsoft.Data.Sqlite;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Migration 0091: host_tasks.runs_at_once (1 by default, 1 to 8) and the cover columns of host_task_runs (null for a run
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
