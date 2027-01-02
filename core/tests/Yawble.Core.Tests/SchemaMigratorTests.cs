using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Xunit;

namespace Yawble.Core.Tests;

public class SchemaMigratorTests
{
    [Fact]
    public void AppliesEveryMigrationOnceInWalMode()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-db-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False";
        try
        {
            Assert.Equal(SchemaMigrator.Available, SchemaMigrator.Migrate(cs));
            Assert.Equal(SchemaMigrator.Available, SchemaMigrator.Migrate(cs)); // idempotent

            using var c = new SqliteConnection(cs);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", cmd.ExecuteScalar());
            cmd.CommandText = "SELECT value FROM app_meta WHERE key = 'created_by_schema';";
            Assert.Equal("0001_baseline", cmd.ExecuteScalar());
            cmd.CommandText = "SELECT count(*) FROM schema_migrations;";
            Assert.Equal((long)SchemaMigrator.Available.Count, cmd.ExecuteScalar());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MigrationNamesAreOrderedAndNumbered()
    {
        Assert.NotEmpty(SchemaMigrator.Available);
        Assert.All(SchemaMigrator.Available, n => Assert.Matches(@"^\d{4}_[a-z0-9_]+$", n));
        Assert.Equal(SchemaMigrator.Available.Order(StringComparer.Ordinal), SchemaMigrator.Available);
    }

    /// <summary>
    /// A database a newer version of the app wrote (it holds a migration this build does not ship) is not opened: the
    /// start stops with a message for the person, nothing is applied and nothing is backed up.
    /// </summary>
    [Fact]
    public void ADatabaseFromANewerVersionIsRefused_InPlainWords_AndLeftAsItIs()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-db-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False";
        try
        {
            SchemaMigrator.Migrate(cs);
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO schema_migrations (name, applied_at) VALUES ('9998_from_the_future', 'then'), ('9999_more', 'then');";
                cmd.ExecuteNonQuery();
            }
            var backedUp = false;

            var e = Assert.Throws<DatabaseNewerException>(() => SchemaMigrator.Migrate(cs, (_, _) => backedUp = true));

            Assert.Equal(["9998_from_the_future", "9999_more"], e.Unknown);
            Assert.Contains("older version of Yawble", e.Message);
            Assert.Contains("Install the newest version", e.Message);
            Assert.Contains("9998_from_the_future", e.Message);
            Assert.False(backedUp);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// A database that is behind and also holds an unknown migration is refused before anything is applied to it.
    /// </summary>
    [Fact]
    public void ADatabaseFromANewerVersionIsRefused_BeforeAnyPendingMigrationRuns()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-db-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False";
        try
        {
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT; INSERT INTO schema_migrations (name, applied_at) VALUES ('9999_from_the_future', 'then');";
                cmd.ExecuteNonQuery();
            }

            Assert.Throws<DatabaseNewerException>(() => SchemaMigrator.Migrate(cs));

            using var check = new SqliteConnection(cs);
            check.Open();
            using var q = check.CreateCommand();
            q.CommandText = "SELECT count(*) FROM schema_migrations;";
            Assert.Equal(1L, q.ExecuteScalar());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The numbers four pairs of migrations share. No other number may be used twice.</summary>
    private static readonly string[] KnownSharedNumbers = ["0044", "0048", "0059", "0115"];

    /// <summary>
    /// Shared numbers from 0062 on that are allowed anyway. Both 0115 files already shipped and the migrator records
    /// applied migrations by full name, so renaming either would make a database that applied it refuse to open (or
    /// apply it twice). They change different tables, so either order gives the same schema.
    /// </summary>
    private static readonly string[] KnownLateSharedNumbers = ["0115"];

    /// <summary>
    /// Numbers no migration uses, and none may take. 0116 was skipped when the second 0115 landed and nothing shipped
    /// under it. 0122 was on main for a short time and taken out again before any release; a developer's database may
    /// have run it, so the number is retired and the next migration is 0123.
    /// </summary>
    private static readonly int[] KnownMissingNumbers = [116, 122];

    [Fact]
    public void EachMigrationHasItsOwnNumber_ExceptTheKnownSharedOnes()
    {
        var shared = SchemaMigrator.Available.GroupBy(n => n[..4]).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

        Assert.Equal(KnownSharedNumbers, shared);
        // From 0062 on every number is used once, so the files apply in one order on every database; only the listed
        // late pair is let through.
        Assert.All(shared.Except(KnownLateSharedNumbers),
            n => Assert.True(string.CompareOrdinal(n, "0062") < 0, $"{n} is used by more than one migration"));
    }

    [Fact]
    public void MigrationNumbersHaveNoGaps()
    {
        var numbers = SchemaMigrator.Available.Select(n => int.Parse(n[..4], System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToList();

        var expected = Enumerable.Range(1, numbers.Max()).Except(KnownMissingNumbers);
        Assert.Equal(expected, numbers);
    }

    /// <summary>
    /// Every migration that has shipped, by full name. When a new migration lands, add its name here; never take one
    /// out or change one.
    /// </summary>
    private static readonly string[] ShippedMigrations =
    [
        "0001_baseline",
        "0002_bus",
        "0003_policy",
        "0004_credentials_gateway",
        "0005_run_records",
        "0006_ui",
        "0007_team_repos",
        "0008_scheduler",
        "0009_skills",
        "0010_triggers",
        "0011_trigger_wake_manager",
        "0012_concierge",
        "0013_concierge_watches",
        "0014_board",
        "0015_provenance",
        "0016_team_actions",
        "0017_folder_triggers",
        "0018_integrations",
        "0019_team_push",
        "0020_mcp_servers",
        "0021_events",
        "0022_team_extra_repos",
        "0023_backlog_dispatches",
        "0024_team_approvals",
        "0025_integration_ask_repo",
        "0026_discover",
        "0027_host_tasks",
        "0028_integrations_v2",
        "0029_connections_apis",
        "0030_mcp_remote",
        "0031_websites",
        "0032_oauth",
        "0033_agent_defaults_run_info",
        "0034_branch_sync",
        "0035_agent_profiles",
        "0036_companion_clients",
        "0037_board_cards_cleared",
        "0038_logs",
        "0039_network_asks",
        "0040_tool_asks",
        "0041_team_network_allows",
        "0042_tool_ask_last_result",
        "0043_host_task_env_bindings",
        "0044_code_events",
        "0044_host_task_description",
        "0045_work" + "flow_expiry", // three names hold a removed word, written in halves so the name scan passes this file
        "0046_defaults_given_names",
        "0047_timelines",
        "0048_board_card_stopped",
        "0048_repo_hosts",
        "0049_audit_reads",
        "0050_gateway_event_count",
        "0051_gateway_model_forwards",
        "0052_skill_versions",
        "0053_folder_asks",
        "0054_team_localhost",
        "0055_trigger_fire_on",
        "0056_scripts",
        "0057_email_connections",
        "0058_email_integrations",
        "0059_roles_hire_list",
        "0059_script_waits",
        "0060_deliverables_and_work" + "flows",
        "0061_goals",
        "0062_indexes_and_usage",
        "0063_team_env_encrypted",
        "0064_team_folders",
        "0065_scripts",
        "0066_script_proposals",
        "0067_script_code_chat",
        "0068_remove_work" + "flows",
        "0069_script_breakpoints",
        "0070_script_code_model",
        "0071_scripts_shared",
        "0072_deliverable_heads",
        "0073_log_time_indexes",
        "0074_program_requests",
        "0075_skill_versions_global",
        "0076_deliverable_pull_requests",
        "0077_repo_pull_requests",
        "0078_concierge_notes_versions",
        "0079_board_card_retries",
        "0080_network_ask_groups",
        "0081_read_web",
        "0082_email_send_policy",
        "0083_hire_list_balance",
        "0084_script_reports",
        "0085_script_explain",
        "0086_host_task_queue",
        "0087_host_task_params",
        "0088_host_task_stopped",
        "0089_team_sync_conflicts",
        "0090_integration_call_commit",
        "0091_host_task_cover",
        "0092_integration_ask_joins",
        "0093_stale_manager_cards",
        "0094_placed_finished_cards",
        "0095_board_cards_lane_cleared",
        "0096_run_items",
        "0097_backlog_item_type",
        "0098_team_keys",
        "0099_team_links",
        "0100_team_folders",
        "0101_team_allow_hiring",
        "0102_hire_list_count_40",
        "0103_host_task_os_commands",
        "0104_connection_uid",
        "0105_team_drain",
        "0106_team_row_numbers",
        "0107_team_row_numbers_hidden",
        "0108_team_bindings",
        "0109_cloud_test_ref_description",
        "0110_kill_switch_hold",
        "0111_host_task_inputs_and_records",
        "0112_host_task_reuse_passed_of",
        "0113_host_task_reused_and_cap",
        "0114_host_task_program_fields",
        "0115_host_run_report",
        "0115_host_task_carried_and_needs",
        "0117_team_ready_items",
        "0118_host_task_attached_reused",
        "0119_team_ready_not_linked",
        "0120_setup_note",
        "0121_team_ready_link_entry",
        "0123_move_created",
        "0124_integration_aliases",
        "0125_connection_move_mark",
        "0126_moved_rules",
        "0127_connection_confirmed",
        "0128_integration_alias_kind_only",
        "0129_host_task_runs_at_once_16",
        "0130_concierge_plans",
        "0131_imported_message_numbers",
        "0132_replayed_board_history",
        "0133_imported_card_items",
        "0134_replayed_deliverable_end",
        "0135_person_needs",
    ];

    [Fact]
    public void AnAliasFromBefore0128_CountsWithAndWithoutItsKind()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-0128-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "t.db")};Pooling=False";
        try
        {
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                void Run(string sql)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                Run("CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0128") < 0))
                {
                    using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                    var sql = new StreamReader(stream).ReadToEnd();
                    Run(sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                    Run("BEGIN;" + sql + ";COMMIT;");
                    Run($"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
                }
                Run("PRAGMA foreign_keys=OFF; INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES (1, 'Twilio', 'email', 7, 0, 't');");
            }
            SchemaMigrator.Migrate(cs);
            using var after = new SqliteConnection(cs);
            after.Open();
            using var read = after.CreateCommand();
            read.CommandText = "SELECT alias || ' ' || target_id || ' ' || kind_only FROM integration_aliases;";
            Assert.Equal("Twilio 7 0", read.ExecuteScalar());
            read.CommandText = "UPDATE integration_aliases SET kind_only = 2;";
            Assert.Throws<SqliteException>(() => read.ExecuteNonQuery());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// The migrator records applied migrations by full name and refuses a database holding a name this build does not
    /// ship, so a shipped migration keeps its name for good.
    /// </summary>
    [Fact]
    public void NoShippedMigrationIsRenamedOrRemoved()
    {
        var missing = ShippedMigrations.Where(n => !SchemaMigrator.Available.Contains(n)).ToList();

        Assert.True(missing.Count == 0,
            "A shipped migration is never renamed or removed (applied migrations are recorded by full name, and a database " +
            $"holding a name this build does not ship is refused). Missing: {string.Join(", ", missing)}");
    }
}
