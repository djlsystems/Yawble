using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// Migration 0060 names the dispatched work a deliverable (it was a workflow) and the automation of the time a workflow
/// (it was a script); 0068 then removes those workflows. A database at 0059 with old rows in it is brought up to date:
/// the deliverable tables and columns are renamed, the rebuilt tables keep their rows, ids and counters, stored kinds,
/// event types and keys are rewritten, and the automation of the time is gone with its member.
/// Fakes only: a temp SQLite file.
/// </summary>
public sealed class Migration0060Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0060-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A database with every migration before 0060 applied (as an older app left it).</summary>
    private void At0059()
    {
        using var c = Open();
        Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
        foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0060") < 0))
        {
            using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
            Exec(c, new StreamReader(stream).ReadToEnd());
            Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
        }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(Cs);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private void Seed()
    {
        using var c = Open();
        Exec(c, "PRAGMA foreign_keys=ON;");
        Exec(c, """
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'now');
            INSERT INTO scripts (id, script_key, name, latest_version, created_at, updated_at) VALUES (7, 'poller', 'Poller', 1, 'now', 'now');
            INSERT INTO script_versions (script_id, version, name, document, ok, check_result, created_at)
                VALUES (7, 1, 'Poller', '{"format":"yawble-script/1","steps":[{"text":"${steps.ask.workflow}"}]}', 1, '{}', 'now');
            INSERT INTO members (id, team_id, name, role, created_at) VALUES (10, 1, 'Ada', 'member', 'now');
            INSERT INTO members (id, team_id, name, role, created_at, kind, script_id, script_version, script_timeout_min, script_max_tells)
                VALUES (12, 1, 'Poller', 'member', 'now', 'script', 7, 1, 5, 3);
            INSERT INTO script_member_state (member_id, variables, updated_at) VALUES (12, '{"after":"9"}', 'now');
            INSERT INTO script_runs (id, team_id, member_id, script_id, script_version, trigger, status, started_at, wait_kind, wait_workflow_id)
                VALUES (40, 1, 12, 7, 1, 'tell', 'waiting', 'now', 'workflow', 812);
            INSERT INTO script_run_steps (run_id, kind, step_id, type, output, status, started_at)
                VALUES (40, 'step', 'ask', 'tell', '{"outcome":"sent","workflow":812}', 'succeeded', 'now');
            INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at) VALUES ('r-1', 'Alpha', 'Ada', 'claude', 'headless', 'x', 'now');
            INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at) VALUES ('script:40', 'Alpha', 'Poller', 'script', 'script', 'script', 'now');
            INSERT INTO messages (type, payload, source, depth, occurred_at) VALUES ('workflow.completed', '{"summary":"the workflow is done"}', 'Alpha/Manager', 0, 'now');
            INSERT INTO messages (type, payload, source, depth, occurred_at)
                VALUES ('agent.needs_decision', '{"kind":"workflow.closeOverFail","idleWorkflowOffer":true}', 'Alpha/Manager', 0, 'now');
            INSERT INTO team_settings (team_id, workflow_expiry_days, updated_at) VALUES (1, 9, 'now');
            INSERT INTO app_defaults (key, value, updated_at) VALUES ('scripts.tellOtherTeams', 'true', 'now');
            """);
        // ids that were used and deleted stay used: the AUTOINCREMENT counter is past them
        Exec(c, "INSERT INTO members (id, team_id, name, role, created_at) VALUES (30, 1, 'Gone', 'member', 'now'); DELETE FROM members WHERE id = 30;");
    }

    [Fact]
    public void RenamesTheDeliverableTablesAndColumns_RewritesStoredKinds_AndTheOldAutomationIsGone()
    {
        At0059();
        Seed();
        var membersSeq = Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'members';");

        var applied = SchemaMigrator.Migrate(Cs);
        Assert.Contains("0060_deliverables_and_workflows", applied);

        foreach (var gone in new[] { "script_versions", "script_run_steps", "script_member_state", "workflow_expiry", "workflows", "workflow_versions", "workflow_runs",
                     "workflow_run_steps", "workflow_member_state", "schemas", "schema_versions" })
            Assert.Equal(0L, Scalar($"SELECT count(*) FROM sqlite_master WHERE name = '{gone}';"));
        // 0065 makes tables named scripts and script_runs (0071: a script that stands alone, and the runs of a team's use of it): they are those, not the old ones.
        Assert.Contains("saved_commit", (string)Scalar("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'scripts';")!);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'script_uses';"));
        Assert.Contains("started_by", (string)Scalar("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'script_runs';")!);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'deliverable_expiry';"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM sqlite_master WHERE name LIKE '%workflow%' OR sql LIKE '%workflow%';"));

        // the rebuilt members table: the agent's row and the counter stay; the old automation's member is removed
        Assert.Equal(1L, Scalar("SELECT count(*) FROM members;"));
        Assert.Equal("agent", Scalar("SELECT kind FROM members WHERE id = 10;"));
        Assert.Equal(membersSeq, Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'members';"));

        // run records: the old automation's run stays, as a headless run under the key 0060 gave it
        Assert.Equal("headless", Scalar("SELECT kind FROM run_records WHERE member = 'Poller';"));
        Assert.Equal("workflow:40", Scalar("SELECT run_key FROM run_records WHERE member = 'Poller';"));
        Assert.Equal("headless", Scalar("SELECT kind FROM run_records WHERE member = 'Ada';"));

        // stored event types, decision kinds and keys; free text stays as written
        Assert.Equal(1L, Scalar("SELECT count(*) FROM messages WHERE type = 'deliverable.completed';"));
        Assert.Equal("{\"summary\":\"the workflow is done\"}", Scalar("SELECT payload FROM messages WHERE type = 'deliverable.completed';"));
        Assert.Equal("{\"kind\":\"deliverable.closeOverFail\",\"idleDeliverableOffer\":true}", Scalar("SELECT payload FROM messages WHERE type = 'agent.needs_decision';"));
        Assert.Equal(9L, Scalar("SELECT deliverable_expiry_days FROM team_settings WHERE team_id = 1;"));
        Assert.Equal("true", Scalar("SELECT value FROM app_defaults WHERE key = 'scripts.tellOtherTeams';"));
        Assert.Equal("ok", Scalar("PRAGMA integrity_check;"));
    }
}
