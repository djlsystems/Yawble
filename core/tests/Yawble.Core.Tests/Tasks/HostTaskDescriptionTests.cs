using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// A program's description: changing only it keeps Always allow (it is text shown to people, nothing that runs), and
/// migration 0109 gives cloud-test-ref its description once, never over one the person set and never to another task.
/// </summary>
public class HostTaskDescriptionTests
{
    private const string Text = "Run all of yawble-cloud's server tests, including the SQL Server ones, for a commit, in a temporary worktree; it does not change your checkout.";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task ChangingOnlyTheDescription_KeepsAlwaysAllow_ChangingTheCommandDoesNot()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        using (Actor.Use(Actor.Window))
        {
            var shown = await rpc.DispatchAsync("tasks.alwaysAllow", new JsonObject { ["teamId"] = f.TeamId, ["name"] = "build" }, Ct);
            await rpc.DispatchAsync("tasks.alwaysAllow", new JsonObject { ["teamId"] = f.TeamId, ["name"] = "build", ["on"] = true, ["key"] = shown!["key"]!.GetValue<string>() }, Ct);
        }
        Assert.Equal("always", await State(f));

        await f.SaveAsync(f.Def() with { Description = "Builds the thing" });
        Assert.Equal("Builds the thing", f.Svc.Store.Task(f.TeamId, "build")!.Def.Description);
        Assert.Equal("always", await State(f));

        await f.SaveAsync(f.Def() with { Description = "  " });
        Assert.Null(f.Svc.Store.Task(f.TeamId, "build")!.Def.Description);
        Assert.Equal("always", await State(f));

        await f.SaveAsync(f.Def(timeout: 90) with { Description = "Builds the thing" });
        Assert.NotEqual("always", await State(f));
    }

    private static Task<string> State(TaskFixture f) => f.Svc.ApprovalStateAsync(f.Svc.Store.Task(f.TeamId, "build")!, Ct);

    private static void Run(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string? Description(SqliteConnection c, string name)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT description FROM host_tasks WHERE name = '{name}';";
        return cmd.ExecuteScalar() is string s ? s : null;
    }

    private static void Add(SqliteConnection c, string name, string? description, string? reason) =>
        Run(c, $"""
            INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections,
                created_at, updated_at, origin, allowed, confirmed, params, description, reason)
            VALUES (1, '{name}', 'main', 'dotnet', '[]', '.', 600, '[]', '[]', 'files', 0, '[]', 't', 't', 'request', 1, 1, '[]',
                {(description is null ? "NULL" : $"'{description.Replace("'", "''")}'")}, {(reason is null ? "NULL" : $"'{reason}'")});
            """);

    [Fact]
    public void Migration0109_SetsTheDescriptionOnce_LeavesASetOneAndOtherTasksAlone()
    {
        using var db = new TempDb();
        using (var s = db.OpenStore()) s.CreateTeam("Alpha");
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        const string reason = "Run the cloud tests on commit b6daba6 (cards 2050 and 2051)";
        Add(c, "cloud-test-ref", null, reason);
        Add(c, "other-ref", null, reason);
        Add(c, "cloud-test-ref-b", "", reason);
        Run(c, "DELETE FROM schema_migrations WHERE name = '0109_cloud_test_ref_description';");
        SchemaMigrator.Migrate(db.ConnectionString);

        Assert.Equal(Text, Description(c, "cloud-test-ref"));
        Assert.Null(Description(c, "other-ref"));
        Assert.Equal("", Description(c, "cloud-test-ref-b"));

        // The person edits it afterwards; running the step again does not touch it.
        Run(c, "UPDATE host_tasks SET description = 'My own words' WHERE name = 'cloud-test-ref';");
        Run(c, "DELETE FROM schema_migrations WHERE name = '0109_cloud_test_ref_description';");
        SchemaMigrator.Migrate(db.ConnectionString);
        Assert.Equal("My own words", Description(c, "cloud-test-ref"));
    }

    [Fact]
    public void Migration0109_LeavesATaskWhoseReasonNamesAnotherCommit()
    {
        using var db = new TempDb();
        using (var s = db.OpenStore()) s.CreateTeam("Alpha");
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        Add(c, "cloud-test-ref", null, "Run the tests on commit 1234567");
        Run(c, "DELETE FROM schema_migrations WHERE name = '0109_cloud_test_ref_description';");
        SchemaMigrator.Migrate(db.ConnectionString);
        Assert.Null(Description(c, "cloud-test-ref"));
    }
}
