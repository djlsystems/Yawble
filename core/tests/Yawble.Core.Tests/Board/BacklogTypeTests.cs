using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A backlog item's type (Fix, Feature, Infrastructure, Research or Other): the migration gives every item already there
/// Other, backlog.add needs one, backlog.edit changes it, backlog.list and backlog.item carry it, and the Manager's
/// backlog tool needs one to add and shows it next to the state.
/// </summary>
public class BacklogTypeTests : IAsyncLifetime
{
    private const string Refusal = "type must be one of: Fix, Feature, Infrastructure, Research, Other";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private BoardStore _store = null!;
    private BoardService _board = null!;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        _store = new BoardStore(_db.ConnectionString);
        _board = new BoardService(_store, _bus);
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<JsonObject> Call(string method, JsonObject p) => (await _board.DispatchAsync(method, p, Ct))!.AsObject();

    [Fact]
    public void TheRefusalAndTheTypesAreTheContractsWordForWord()
    {
        Assert.Equal(Refusal, BacklogTypes.Refusal);
        Assert.Equal(["Fix", "Feature", "Infrastructure", "Research", "Other"], BacklogTypes.All);
        Assert.Equal(BacklogTypes.All, BacklogTypes.Meanings.Select(m => m.Type));
    }

    [Fact]
    public void TheMigration_GivesEveryItemAlreadyThere_LiveAndArchived_Other_AndTheColumnTakesOnlyTheFive()
    {
        const string migration = "0097_backlog_item_type";
        var live = _store.AddItem("Live", "", "alpha", "Fix");
        var archived = _store.AddItem("Old", "", null, "Research");
        _store.SaveItem(_store.Item(archived.Id)! with { ArchivedAt = _store.Now() });

        // Back to a database from before the migration: no type column; then the migrator applies it.
        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            Exec(c, $"ALTER TABLE backlog_items DROP COLUMN type; DELETE FROM schema_migrations WHERE name = '{migration}';");
        }
        Assert.Contains(migration, SchemaMigrator.Migrate(_db.ConnectionString));

        Assert.Equal("Other", _store.Item(live.Id)!.Type);
        Assert.Equal("Other", _store.Item(archived.Id)!.Type);
        Assert.NotNull(_store.Item(archived.Id)!.ArchivedAt);
        using var c2 = new SqliteConnection(_db.ConnectionString);
        c2.Open();
        Assert.Throws<SqliteException>(() => Exec(c2, $"UPDATE backlog_items SET type = 'fix' WHERE id = {live.Id};")); // canonical spelling only
        Assert.Throws<SqliteException>(() => Exec(c2, $"UPDATE backlog_items SET type = 'Bug' WHERE id = {live.Id};"));
        Exec(c2, "INSERT INTO backlog_items (title, body, position, created_at, updated_at) VALUES ('raw', '', 99, 't', 't');");
        Assert.Equal("Other", _store.Items().Single(i => i.Title == "raw").Type); // the column's default
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bug")]
    [InlineData("Fixes")]
    [InlineData("Fix, Feature")]
    public async Task AddRefusesAMissingOrUnknownType_WithTheContractsSentence_AndAddsNothing(string? type)
    {
        var p = new JsonObject { ["title"] = "Fix the login form" };
        if (type is not null) p["type"] = type;
        var e = await Assert.ThrowsAsync<RpcException>(() => Call("backlog.add", p));
        Assert.Equal(("bad_params", Refusal), (e.Code, e.Message));
        Assert.Empty(_store.Items());
    }

    [Fact]
    public async Task AddRefusesAJsonNullOrANonTextType()
    {
        foreach (var bad in new JsonNode?[] { null, JsonValue.Create(3), new JsonArray("Fix"), new JsonObject { ["type"] = "Fix" }, JsonValue.Create(true) })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => Call("backlog.add", new JsonObject { ["title"] = "t", ["type"] = bad }));
            Assert.Equal(Refusal, e.Message);
        }
        Assert.Empty(_store.Items());
    }

    [Theory]
    [InlineData("Fix", "Fix")]
    [InlineData("fix", "Fix")]
    [InlineData("FEATURE", "Feature")]
    [InlineData(" infrastructure ", "Infrastructure")]
    [InlineData("rEsEaRcH", "Research")]
    [InlineData("other", "Other")]
    public async Task AddTakesAnyLetterCase_AndKeepsTheCanonicalSpelling_InItsAnswerListAndItem(string given, string kept)
    {
        var added = await Call("backlog.add", new JsonObject { ["title"] = "x", ["type"] = given });
        Assert.Equal(kept, added["type"]!.GetValue<string>());
        var id = added["id"]!.GetValue<long>();
        Assert.Equal(kept, _store.Item(id)!.Type);
        var listed = (await _board.DispatchAsync("backlog.list", new JsonObject(), Ct))!.AsArray();
        Assert.Equal(kept, Assert.Single(listed)!["type"]!.GetValue<string>());
        Assert.Equal(kept, (await Call("backlog.item", new JsonObject { ["id"] = id }))["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task EditChangesTheType_KeepsItWhenAbsentOrNull_AndRefusesAnUnknownOne()
    {
        var id = (await Call("backlog.add", new JsonObject { ["title"] = "x", ["type"] = "Fix" }))["id"]!.GetValue<long>();

        Assert.Equal("Research", (await Call("backlog.edit", new JsonObject { ["id"] = id, ["type"] = "research" }))["type"]!.GetValue<string>());
        Assert.Equal("Research", (await Call("backlog.edit", new JsonObject { ["id"] = id, ["title"] = "y" }))["type"]!.GetValue<string>());
        Assert.Equal("Research", (await Call("backlog.edit", new JsonObject { ["id"] = id, ["type"] = null }))["type"]!.GetValue<string>());

        foreach (var bad in new JsonNode?[] { "Bug", "", " ", JsonValue.Create(1) })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => Call("backlog.edit", new JsonObject { ["id"] = id, ["type"] = bad, ["title"] = "changed" }));
            Assert.Equal(("bad_params", Refusal), (e.Code, e.Message));
        }
        var item = _store.Item(id)!;
        Assert.Equal(("Research", "y"), (item.Type, item.Title)); // a refused edit changes nothing

        // Archiving and restoring keep it; the archived list carries it too.
        await Call("backlog.archive", new JsonObject { ["id"] = id });
        var archived = (await _board.DispatchAsync("backlog.list", new JsonObject { ["archived"] = true }, Ct))!.AsArray();
        Assert.Equal("Research", Assert.Single(archived)!["type"]!.GetValue<string>());
        Assert.Equal("Research", (await Call("backlog.restore", new JsonObject { ["id"] = id }))["type"]!.GetValue<string>());
    }

    [Fact]
    public void TheStoreRefusesAnUnknownType_AndAddsOtherWhenNoneIsGiven()
    {
        Assert.Equal(Refusal, Assert.Throws<ArgumentException>(() => _store.AddItem("x", "", null, "Bug")).Message.Split(" (Parameter")[0]);
        Assert.Empty(_store.Items());
        Assert.Equal("Other", _store.AddItem("y", "", null).Type);
    }

    // ---------------------------------------------------------------- the Manager's backlog tool

    private static async Task<(string Text, bool Error)> Tool(RunContext run, string tool, JsonObject args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    private static async Task<JsonObject> BacklogToolSchema(RunContext run)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        return JsonNode.Parse(reply.Json!)!["result"]!["tools"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "backlog")!.AsObject();
    }

    [Fact]
    public async Task TheBusTool_NeedsATypeToAdd_ShowsItNextToTheState_AndDescribesEachType()
    {
        using var db = new TempDb();
        var store = new BoardStore(db.ConnectionString);
        string? missing = null, unknown = null, added = null, listed = null, shown = null;
        bool missingError = false, unknownError = false;
        JsonObject? schema = null;
        var managerRuns = 0;
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            if (Interlocked.Increment(ref managerRuns) > 1) return RunResult.Ok;
            schema = await BacklogToolSchema(run);
            (missing, missingError) = await Tool(run, "backlog", new JsonObject { ["action"] = "add", ["title"] = "Rate-limit the login" });
            (unknown, unknownError) = await Tool(run, "backlog", new JsonObject { ["action"] = "add", ["title"] = "Rate-limit the login", ["type"] = "Bug" });
            (added, _) = await Tool(run, "backlog", new JsonObject { ["action"] = "add", ["title"] = "Rate-limit the login", ["body"] = "seen", ["type"] = " fix " });
            var item = store.Items().Single();
            store.SaveItem(item with { DispatchedTeam = "Alpha" });
            (listed, _) = await Tool(run, "backlog", new JsonObject { ["action"] = "list" });
            (shown, _) = await Tool(run, "backlog", new JsonObject { ["action"] = "show", ["item"] = item.Label });
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        engine.Board = new BoardService(store, engine);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "file a follow-up", ct: Ct);
        await Wait.UntilAsync(() => shown is not null, "the Manager's run");

        Assert.True(missingError);
        Assert.Contains(Refusal, missing);
        Assert.True(unknownError);
        Assert.Contains(Refusal, unknown);
        Assert.StartsWith("ok: added B001 [Fix] \"Rate-limit the login\"", added);
        Assert.Equal("Fix", Assert.Single(store.Items()).Type);
        Assert.Equal("B001 [pending] [Fix] Rate-limit the login", listed);
        Assert.StartsWith("B001 [pending] [Fix]: Rate-limit the login\n\nseen", shown);

        var type = schema!["inputSchema"]!["properties"]!["type"]!["description"]!.GetValue<string>();
        Assert.Contains("pick the type that best fits the work", type);
        foreach (var (t, meaning) in BacklogTypes.Meanings) Assert.Contains($"{t}: {meaning}.", type);
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
