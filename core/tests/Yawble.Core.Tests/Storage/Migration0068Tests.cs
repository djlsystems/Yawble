using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// Migration 0068: workflows are removed. A database at 0067 with workflow members, their triggers, runs and settings in
/// it is brought up to date: every workflow member goes with what addresses it, the workflow and schema tables are
/// dropped, members and run_records are rebuilt without the workflow columns and kinds (rows, ids and counters kept),
/// and the kinds and keys scripts share are rewritten. Agents, scripts and their rows are untouched.
/// Fakes only: a temp SQLite file.
/// </summary>
public sealed class Migration0068Tests : IDisposable
{
    private const string Migration = "0068_remove_workflows";
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0068-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A database with every migration before 0068 applied (as the version before left it).</summary>
    private void At0067()
    {
        using var c = Open();
        Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
        foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0068") < 0))
        {
            using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
            var sql = new StreamReader(stream).ReadToEnd();
            // As the migrator runs it: a migration that rebuilds a table says so, and runs with foreign keys off.
            Exec(c, sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
            Exec(c, "BEGIN;" + sql + ";COMMIT;");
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

    private List<string> Column(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.IsDBNull(0) ? "null" : Convert.ToString(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return list;
    }

    /// <summary>
    /// Teams Alpha and Beta. Alpha: the Manager (9), the agent Ada (10), the workflow member Poller (12) and the script's
    /// member Sorter (14). Beta: the workflow member Filer (15). Each kind of member has a trigger and rows that address it.
    /// </summary>
    private void Seed()
    {
        using var c = Open();
        Exec(c, "PRAGMA foreign_keys=ON;");
        Exec(c, """
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'now'), (2, 'Beta', 'now');
            INSERT INTO workflows (id, workflow_key, name, latest_version, created_at, updated_at) VALUES (7, 'poller', 'Poller', 1, 'now', 'now');
            INSERT INTO workflow_versions (workflow_id, version, name, document, ok, check_result, created_at) VALUES (7, 1, 'Poller', '{}', 1, '{}', 'now');
            INSERT INTO schemas (id, name, latest_version, created_at, updated_at) VALUES (3, 'Invoice', 1, 'now', 'now');
            INSERT INTO schema_versions (schema_id, version, document, created_at) VALUES (3, 1, '{}', 'now');

            INSERT INTO members (id, team_id, name, role, created_at) VALUES (9, 1, 'Manager', 'manager', 'now');
            INSERT INTO members (id, team_id, name, role, cli, instructions, created_at, given_name, hire_role)
                VALUES (10, 1, 'Ada', 'member', 'codex', 'be brief', 'then', 'Ada L.', 'developer');
            INSERT INTO members (id, team_id, name, role, created_at, kind, workflow_id, workflow_version, settings, bindings, workflow_timeout_min, workflow_max_tells)
                VALUES (12, 1, 'Poller', 'member', 'now', 'workflow', 7, 1, '{"to":"x"}', '{"mail":"inbox"}', 5, 3);
            INSERT INTO members (id, team_id, name, role, created_at, kind, settings) VALUES (14, 1, 'Sorter', 'member', 'now', 'script', '{"folder":"in"}');
            INSERT INTO members (id, team_id, name, role, created_at, kind, workflow_id) VALUES (15, 2, 'Filer', 'member', 'now', 'workflow', 7);
            INSERT INTO scripts (id, team_id, key, name, member_id, created_at, updated_at) VALUES (3, 1, 'sorter', 'Sorter', 14, 'now', 'now');
            INSERT INTO script_runs (id, script_id, started_by, status, started_at) VALUES (5, 3, 'trigger:22', 'succeeded', 'now');

            INSERT INTO triggers (id, team_id, member_id, name, kind, interval_sec, instruction, created_at, updated_at) VALUES (20, 1, 10, 'nightly', 'every', 3600, 'check', 'now', 'now');
            INSERT INTO triggers (id, team_id, member_id, name, kind, interval_sec, instruction, created_at, updated_at) VALUES (21, 1, 12, 'poll', 'every', 60, '', 'now', 'now');
            INSERT INTO triggers (id, team_id, member_id, name, kind, interval_sec, instruction, created_at, updated_at) VALUES (22, 1, 14, 'sort', 'every', 60, '', 'now', 'now');
            INSERT INTO triggers (id, team_id, member_id, name, kind, interval_sec, instruction, created_at, updated_at) VALUES (23, 2, 15, 'file', 'every', 60, '', 'now', 'now');

            INSERT INTO workflow_member_state (member_id, variables, updated_at) VALUES (12, '{"after":"9"}', 'now');
            INSERT INTO workflow_runs (id, team_id, member_id, workflow_id, workflow_version, trigger, status, started_at) VALUES (40, 1, 12, 7, 1, 'trigger:21', 'succeeded', 'now');
            INSERT INTO workflow_runs (id, team_id, workflow_id, workflow_version, trigger, status, test, started_at) VALUES (41, 1, 7, 1, 'test', 'succeeded', 1, 'now');
            INSERT INTO workflow_run_steps (run_id, kind, step_id, type, status, started_at) VALUES (40, 'step', 'list', 'integration', 'succeeded', 'now');

            INSERT INTO messages (seq, type, payload, source, depth, occurred_at) VALUES (1, 'agent.needs_decision', '{"summary":"the workflow failed 3 times"}', 'Alpha/Poller', 0, 'now');
            INSERT INTO runs (id, member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES (1, 10, 1, 1, 1, 1, 'completed', 'now', 'now');
            INSERT INTO runs (id, member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES (2, 12, 2, 1, 1, 1, 'completed', 'now', 'now');
            INSERT INTO sessions (member_id, queue_id, state, queued_at, started_at) VALUES (12, 3, 'ended', 'now', 'now'), (10, 4, 'ended', 'now', 'now');
            INSERT INTO run_queue (member_id, enqueued_at) VALUES (12, 'now'), (10, 'now');
            INSERT INTO wakes (member_id, causation_seq, due_at, note, created_at) VALUES (12, 1, 'later', 'again', 'now'), (10, 1, 'later', 'again', 'now');
            INSERT INTO member_clones (member_id, path, branch, created_at) VALUES (12, 'p12', 'b', 'now'), (10, 'p10', 'b', 'now');
            INSERT INTO member_extra_clones (member_id, repo_name, path, branch, created_at) VALUES (12, 'docs', 'p12d', 'b', 'now'), (10, 'docs', 'p10d', 'b', 'now');
            INSERT INTO member_settings (member_id, model, updated_at) VALUES (12, '', 'now'), (10, 'fast', 'now');
            INSERT INTO member_policy (member_id, override_json, updated_at) VALUES (12, '{}', 'now'), (10, '{}', 'now');
            INSERT INTO subscriptions (subscriber, type) VALUES ('Alpha/Poller', 'agent.instruction'), ('Alpha/Ada', 'agent.instruction'), ('Beta/Filer', 'agent.instruction');
            INSERT INTO cursors (subscriber, position) VALUES ('Alpha/Poller', 1), ('Alpha/Ada', 1);
            INSERT INTO pending_deliveries (subscriber, seq) VALUES ('Alpha/Poller', 1), ('Alpha/Ada', 1);
            INSERT INTO network_asks (id, at, team_id, member, member_id, host, last_seen) VALUES (1, 'now', 1, 'Alpha/Poller', 12, 'api.example.test', 'now');
            INSERT INTO network_asks (id, at, team_id, member, member_id, host, last_seen) VALUES (2, 'now', 1, 'Alpha/Ada', 10, 'api.example.test', 'now');
            INSERT INTO network_asks (id, at, team_id, member, member_id, host, last_seen) VALUES (3, 'now', 2, 'Beta/Filer', NULL, 'files.example.test', 'now');
            INSERT INTO folder_asks (id, at, team_id, member_id, member, asked_by, path, access, reason) VALUES (1, 'now', 1, 12, 'Poller', 'Poller', 'Z:\in', 'read', 'reads it');
            INSERT INTO folder_asks (id, at, team_id, member_id, member, asked_by, path, access, reason) VALUES (2, 'now', 1, 10, 'Ada', 'Ada', 'Z:\in', 'read', 'reads it');

            INSERT INTO run_records (id, run_key, team, member, cli, kind, backend, started_at) VALUES (1, 'r-1', 'Alpha', 'Ada', 'claude', 'headless', 'x', 'now');
            INSERT INTO run_records (id, run_key, team, member, cli, kind, backend, started_at) VALUES (2, 'workflow:40', 'Alpha', 'Poller', 'workflow', 'workflow', 'workflow', 'now');
            INSERT INTO run_records (id, run_key, team, member, cli, kind, backend, started_at) VALUES (3, 'r-3', 'Alpha', 'Ada', 'claude', 'interactive', 'x', 'now');

            INSERT INTO integration_calls (id, at, integration, team, member, args, decision, via) VALUES (1, 'now', 'api:sms', 'Alpha', 'Alpha/Poller', '["CreateMessage","{}","workflow run 40"]', 'allow', 'workflow');
            INSERT INTO integration_calls (id, at, integration, team, member, args, decision, via) VALUES (2, 'now', 'email:Inbox', 'Alpha', 'Alpha/Sorter', '["get","{}","workflow run script run 5","host h","1 message"]', 'allow', 'workflow');
            INSERT INTO integration_calls (id, at, integration, team, member, args, decision, via)
                VALUES (3, 'now', 'email:Inbox', 'Alpha', 'Alpha/Sorter', '["list","{}","workflow runs script run 3 to script run 9","host h","4 messages","3 calls this hour"]', 'allow', 'workflow');
            INSERT INTO integration_calls (id, at, integration, team, member, args, decision, via) VALUES (4, 'now', 'gh', 'Alpha', 'Alpha/Ada', '["run","list","--workflow","ci"]', 'allow', 'bus');
            INSERT INTO integration_calls (id, at, integration, team, member, args, decision, via)
                VALUES (5, 'now', 'email:Inbox', 'Alpha', 'Alpha/Poller', '["list","{}","workflow runs 38 to 40","host h","2 messages","2 calls this hour"]', 'allow', 'workflow');

            INSERT INTO app_defaults (key, value, updated_at) VALUES ('workflows.tellOtherTeams', 'false', 'then');
            INSERT INTO app_defaults (key, value, updated_at) VALUES ('workflows.folderQueue.12', '[]', 'now');
            INSERT INTO app_defaults (key, value, updated_at) VALUES ('scripts.folderQueue.3', '[1]', 'now');
            """);
        // ids that were used and deleted stay used: the AUTOINCREMENT counters are past them
        Exec(c, "INSERT INTO members (id, team_id, name, role, created_at) VALUES (30, 1, 'Gone', 'member', 'now'); DELETE FROM members WHERE id = 30;");
        Exec(c, "INSERT INTO run_records (id, run_key, team, member, cli, kind, backend, started_at) VALUES (50, 'r-50', 'Alpha', 'Ada', 'claude', 'headless', 'x', 'now'); DELETE FROM run_records WHERE id = 50;");
    }

    [Fact]
    public void TheWorkflowMembersGo_WithTheirTriggersAndEverythingThatAddressesThem_AndTheOthersStay()
    {
        At0067();
        Seed();

        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));

        Assert.Equal(["9", "10", "14"], Column("SELECT id FROM members ORDER BY id;"));
        Assert.Equal(["20", "22"], Column("SELECT id FROM triggers ORDER BY id;"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM triggers WHERE member_id NOT IN (SELECT id FROM members);"));
        foreach (var table in new[] { "runs", "sessions", "run_queue", "wakes", "member_clones", "member_extra_clones", "member_settings", "member_policy" })
            Assert.Equal(["10"], Column($"SELECT member_id FROM {table} ORDER BY member_id;"));
        foreach (var table in new[] { "subscriptions", "cursors", "pending_deliveries" })
            Assert.Equal(["Alpha/Ada"], Column($"SELECT subscriber FROM {table} ORDER BY subscriber;"));

        // their waiting asks are closed, as when a member is removed; another member's wait on
        Assert.Equal(["closed", "pending", "closed"], Column("SELECT state FROM network_asks ORDER BY id;"));
        Assert.Equal("closed: Poller was removed from the team", Scalar("SELECT note FROM network_asks WHERE id = 1;"));
        Assert.Equal("closed: Filer was removed from the team", Scalar("SELECT note FROM network_asks WHERE id = 3;"));
        Assert.Equal(["closed", "pending"], Column("SELECT state FROM folder_asks ORDER BY id;"));
        // its messages stay in the log
        Assert.Equal(1L, Scalar("SELECT count(*) FROM messages WHERE source = 'Alpha/Poller';"));

        // the script, its member, its trigger, its runs and its waiting folder fires are as they were
        Assert.Equal("script|{\"folder\":\"in\"}", Scalar("SELECT kind || '|' || settings FROM members WHERE id = 14;"));
        // (0071: the member and the runs are those of the team's use of the script, which keeps the script's id)
        Assert.Equal(14L, Scalar("SELECT member_id FROM script_uses WHERE id = 3 AND script_id = 3;"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM script_runs WHERE use_id = 3;"));
        Assert.Equal("[1]", Scalar("SELECT value FROM app_defaults WHERE key = 'scripts.folderQueue.3';"));
    }

    [Fact]
    public void TheWorkflowTablesAndColumnsAreGone_AndTheRebuiltTablesKeepTheirRowsIdsCountersAndIndexes()
    {
        At0067();
        Seed();
        var membersSeq = Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'members';");
        var recordsSeq = Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'run_records';");
        var indexesBefore = Column("SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name IN ('members', 'run_records') AND name NOT LIKE 'sqlite_autoindex%' ORDER BY name;");

        SchemaMigrator.Migrate(Cs);

        // nothing in the schema is named after workflows or the schema library
        Assert.Equal(0L, Scalar("SELECT count(*) FROM sqlite_master WHERE name LIKE '%workflow%' OR sql LIKE '%workflow%' OR name LIKE 'schemas%' OR name LIKE 'schema\\_versions%' ESCAPE '\\' OR name LIKE '%\\_0068' ESCAPE '\\';"));
        // (the columns this step leaves, in order; a later step may add columns after them or among them)
        var memberColumns = Column("SELECT name FROM pragma_table_info('members') ORDER BY cid;");
        Assert.Equal(["id", "team_id", "name", "role", "cli", "instructions", "created_at", "given_name", "kind", "settings", "hire_role"],
            memberColumns.Where(n => n != "number"));
        Assert.DoesNotContain("workflow_id", memberColumns);

        // members: the rows that stay keep every value; the counter is kept, so a used id is not given again
        Assert.Equal("1|Ada|member|codex|be brief|then|Ada L.|agent|developer",
            Scalar("SELECT team_id || '|' || name || '|' || role || '|' || cli || '|' || instructions || '|' || created_at || '|' || given_name || '|' || kind || '|' || hire_role FROM members WHERE id = 10;"));
        Assert.Equal(membersSeq, Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'members';"));
        using (var c = Open())
        {
            Exec(c, "INSERT INTO members (team_id, name, role, created_at) VALUES (1, 'New', 'member', 'now');");
            Assert.Equal(31L, Scalar("SELECT id FROM members WHERE name = 'New';"));
            // a member is an agent or a script's member; a team has one Manager
            Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO members (team_id, name, role, created_at, kind) VALUES (1, 'Old', 'member', 'now', 'workflow');"));
            Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO members (team_id, name, role, created_at) VALUES (1, 'Second', 'manager', 'now');"));
            Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO members (team_id, name, role, created_at) VALUES (1, 'ada', 'member', 'now');"));
        }

        // run records: a workflow run's row stays, as a headless run; the others are as they were
        Assert.Equal(["headless", "headless", "interactive"], Column("SELECT kind FROM run_records ORDER BY id;"));
        Assert.Equal("workflow:40|workflow|workflow", Scalar("SELECT run_key || '|' || cli || '|' || backend FROM run_records WHERE id = 2;"));
        Assert.Equal(recordsSeq, Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'run_records';"));
        using (var c = Open())
        {
            Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at) VALUES ('w', 'Alpha', 'Ada', 'x', 'workflow', 'x', 'now');"));
            Exec(c, "INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at) VALUES ('r-new', 'Alpha', 'Ada', 'claude', 'headless', 'x', 'now');");
            Assert.Equal(51L, Scalar("SELECT id FROM run_records WHERE run_key = 'r-new';"));
        }
        // The rebuilt tables keep every index they had; run_records has one more, the Logs' index by time (0073).
        // Later steps may add more (0106: the members' per-team number).
        var indexesAfter = Column("SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name IN ('members', 'run_records') AND name NOT LIKE 'sqlite_autoindex%' ORDER BY name;");
        foreach (var index in indexesBefore.Append("ix_run_records_at"))
            Assert.Contains(index, indexesAfter);

        // the keys are on and hold: deleting a member takes its trigger and its team's use of the script with it (0071: the script itself stays)
        using (var c = Open())
        {
            Exec(c, "PRAGMA foreign_keys=ON;");
            Exec(c, "DELETE FROM members WHERE id = 14;");
            Assert.Equal(0L, Scalar("SELECT count(*) FROM triggers WHERE id = 22;"));
            Assert.Equal(0L, Scalar("SELECT count(*) FROM script_uses WHERE id = 3;"));
            Assert.Equal(1L, Scalar("SELECT count(*) FROM scripts WHERE id = 3;"));
        }
        Assert.Equal("ok", Scalar("PRAGMA integrity_check;"));
        Assert.Null(Scalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public void ToolCallRowsSayScript_AndTheTellOtherTeamsSettingKeepsItsValueUnderItsKey()
    {
        At0067();
        Seed();

        SchemaMigrator.Migrate(Cs);

        Assert.Equal(["script", "script", "script", "bus", "script"], Column("SELECT via FROM integration_calls ORDER BY id;"));
        Assert.Equal("""["CreateMessage","{}","script run 40"]""", Scalar("SELECT args FROM integration_calls WHERE id = 1;"));
        Assert.Equal("""["get","{}","script run 5","host h","1 message"]""", Scalar("SELECT args FROM integration_calls WHERE id = 2;"));
        Assert.Equal("""["list","{}","script runs 3 to 9","host h","4 messages","3 calls this hour"]""", Scalar("SELECT args FROM integration_calls WHERE id = 3;"));
        // an agent's call is as it was written
        Assert.Equal("""["run","list","--workflow","ci"]""", Scalar("SELECT args FROM integration_calls WHERE id = 4;"));
        Assert.Equal("""["list","{}","script runs 38 to 40","host h","2 messages","2 calls this hour"]""", Scalar("SELECT args FROM integration_calls WHERE id = 5;"));

        Assert.Equal(["scripts.folderQueue.3", "scripts.tellOtherTeams"], Column("SELECT key FROM app_defaults WHERE key LIKE 'scripts.%' OR key LIKE 'workflows.%' ORDER BY key;"));
        Assert.Equal("false|then", Scalar("SELECT value || '|' || updated_at FROM app_defaults WHERE key = 'scripts.tellOtherTeams';"));
        Assert.False(new Yawble.Core.Scripts.ScriptStore(Cs).TellOtherTeams());
    }

    [Fact]
    public void ADatabaseWithNoWorkflows_KeepsEveryMember_AndTheSettingIsOnByDefault()
    {
        At0067();
        using (var c = Open())
            Exec(c, """
                INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'now');
                INSERT INTO members (id, team_id, name, role, created_at) VALUES (9, 1, 'Manager', 'manager', 'now'), (10, 1, 'Ada', 'member', 'now');
                """);

        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));

        Assert.Equal(["9", "10"], Column("SELECT id FROM members ORDER BY id;"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM app_defaults WHERE key LIKE '%tellOtherTeams';"));
        Assert.True(new Yawble.Core.Scripts.ScriptStore(Cs).TellOtherTeams());
        Assert.Equal(SchemaMigrator.Available.Order(StringComparer.Ordinal), SchemaMigrator.Migrate(Cs)); // a second time changes nothing
    }
}
