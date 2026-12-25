using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The item of an MCP server's variables lists every secret that the save needs, saved through the real <c>integrations.mcpSave</c>
/// with the parameters the Ready box sends: a secret the server's Connection has no secret field for, and a secret whose field has no stored value.
/// </summary>
public partial class TeamMoveReadyTests
{
    private sealed record McpMove(MoveRig R, long Team) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => R.DisposeAsync();
    }

    private static async Task<McpMove> McpStart(Action<MoveRig> seed)
    {
        var r = await MoveRig.Start(Ct);
        seed(r);
        r.TargetEngine.LinkCreator = r.Create;
        var (result, _) = await Move(r);
        var conns = r.TargetConnections;
        r.TargetEngine.ReadyChecklist.Probe = new DependencyProbe(connectionState: (_, name, fields) =>
            conns.List().FirstOrDefault(c => c.Name == name) is { } have && fields.All(f => conns.Secrets(have.Id).ContainsKey(f)) ? ConnectionState.Ready : ConnectionState.NotWorking);
        return new McpMove(r, result.Import.TeamId);
    }

    private static async Task<List<JsonObject>> ReadyNow(McpMove g) => [.. (await g.R.TargetEngine.ReadyChecklistAsync(g.Team, Ct)).Select(i => i.ToJson())];

    private static JsonObject? EnvItem(List<JsonObject> items, string server) =>
        items.SingleOrDefault(i => i["what"]?.GetValue<string>() == "mcpEnv" && i["name"]!.GetValue<string>() == server);

    private static bool HasConnectionItem(List<JsonObject> items, string name) =>
        items.Any(i => i["what"]?.GetValue<string>() == "connection" && i["name"]!.GetValue<string>() == name);

    private static string[] KeysOf(JsonObject? item) => item is null ? [] : [.. item["fields"]!.AsArray().Select(f => f!["key"]!.GetValue<string>())];

    /// <summary>What the Ready box sends for an MCP item: the secrets typed, and the whole variable list when a plain one was typed.</summary>
    private static async Task SaveMcpTyped(McpMove g, JsonObject item, Dictionary<string, string> typed)
    {
        var id = item["id"]!.GetValue<long>();
        var values = new Dictionary<string, string>();
        foreach (var f in item["fields"]!.AsArray()) { var k = f!["key"]!.GetValue<string>(); if (typed.TryGetValue(k, out var v) && v.Length > 0) values[k] = v; }
        var row = ((JsonArray)(await g.R.TargetIntegrations.DispatchAsync("integrations.mcpList", new JsonObject(), Ct))!).Select(n => n!.AsObject())
            .Single(s => s["name"]!.GetValue<string>() == item["name"]!.GetValue<string>() && (s["id"] is null || s["id"]!.GetValue<long>() == id));
        var secrets = new JsonObject();
        var env = row["env"]!.AsArray();
        foreach (var v in env) if (v!["secret"]!.GetValue<bool>() && values.TryGetValue(v["name"]!.GetValue<string>(), out var sv)) secrets[v["name"]!.GetValue<string>()] = sv;
        var p = new JsonObject { ["name"] = row["name"]!.GetValue<string>(), ["command"] = row["command"]!.GetValue<string>(), ["secrets"] = secrets };
        if (env.Any(v => !v!["secret"]!.GetValue<bool>() && values.ContainsKey(v["name"]!.GetValue<string>())))
        {
            var list = new JsonArray();
            foreach (var v in env)
            {
                var n = v!["name"]!.GetValue<string>();
                if (v["secret"]!.GetValue<bool>()) list.Add(new JsonObject { ["name"] = n, ["secret"] = true });
                else list.Add(new JsonObject { ["name"] = n, ["secret"] = false, ["value"] = values.TryGetValue(n, out var pv) ? pv : v["value"]?.GetValue<string>() ?? "" });
            }
            p["env"] = list;
        }
        await g.R.TargetIntegrations.DispatchAsync("integrations.mcpSave", p, Ct);
    }

    private static string Kept(McpMove g, string name, string type) =>
        g.R.Created.Preview(MoveRig.MoveId, g.Team).Single(i => i.Name == name && i.Type == type).Keep ?? "removable";

    private static long ConnectionId(McpMove g, string name) => g.R.TargetConnections.List().Single(c => c.Name == name).Id;

    private static string McpRow(McpMove g, string name)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(g.R.TargetDb.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name, command, args, env, connection_id, updated_at FROM mcp_servers WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        using var rd = cmd.ExecuteReader();
        return rd.Read() ? string.Join(",", Enumerable.Range(0, rd.FieldCount).Select(i => rd.IsDBNull(i) ? "NULL" : rd.GetValue(i).ToString())) : "";
    }

    private static void SeedShared3(MoveRig r)
    {
        var shared3 = r.SrcConn("Shared3", "secret", MoveRig.FieldsJson(("A3", true, null)));
        r.SrcMcp("srv3", "npx", "[\"s3\"]", env: "[{\"name\":\"A3\",\"secret\":true},{\"name\":\"B3\",\"secret\":true}]", connection: shared3);
    }

    private static void SeedMix(MoveRig r)
    {
        var mix = r.SrcConn("MixConn", "secret", MoveRig.FieldsJson(("S", true, null)));
        r.SrcMcp("mix", "npx", "[\"m\"]", env: "[{\"name\":\"S\",\"secret\":true},{\"name\":\"P_TOKEN\",\"secret\":false,\"value\":\"abc\"}]", connection: mix);
    }

    private static void StoreSecret(McpMove g, string connection, string key, string value) =>
        g.R.TargetConnections.Save(ConnectionId(g, connection), connection, [new(key, key, true, null)], new Dictionary<string, string> { [key] = value });

    [Fact]
    public async Task AServerWhoseConnectionHasOneOfItsTwoSecretsWithNothingStored_ListsBoth_AndBothSavedTogetherAreAccepted()
    {
        await using var g = await McpStart(SeedShared3);
        var items = await ReadyNow(g);
        Assert.Equal(["A3", "B3"], KeysOf(EnvItem(items, "srv3")));
        Assert.True(HasConnectionItem(items, "Shared3"));

        await SaveMcpTyped(g, EnvItem(items, "srv3")!, new() { ["A3"] = "typed-a3", ["B3"] = "typed-b3" });

        var secrets = g.R.TargetConnections.Secrets(ConnectionId(g, "Shared3"));
        Assert.Equal("typed-a3", secrets["A3"]);
        Assert.Equal("typed-b3", secrets["B3"]);
        var after = await ReadyNow(g);
        Assert.Null(EnvItem(after, "srv3"));
        Assert.False(HasConnectionItem(after, "Shared3"));
        // the Connection got a field the move did not make, so it stays after Remove; the server is as the move made it
        Assert.Equal("changed", Kept(g, "Shared3", "connection"));
        Assert.Equal("removable", Kept(g, "srv3", "mcp"));
    }

    [Fact]
    public async Task WhenTheConnectionsSecretIsTypedFirst_TheServersItemListsOnlyTheOther_AndThatSaveIsAccepted()
    {
        await using var g = await McpStart(SeedShared3);
        StoreSecret(g, "Shared3", "A3", "typed-a3");

        var items = await ReadyNow(g);
        Assert.Equal(["B3"], KeysOf(EnvItem(items, "srv3")));
        await SaveMcpTyped(g, EnvItem(items, "srv3")!, new() { ["B3"] = "typed-b3" });

        var secrets = g.R.TargetConnections.Secrets(ConnectionId(g, "Shared3"));
        Assert.Equal("typed-a3", secrets["A3"]);
        Assert.Equal("typed-b3", secrets["B3"]);
        Assert.Null(EnvItem(await ReadyNow(g), "srv3"));
    }

    [Fact]
    public async Task AnEmptyPlainVariableBesideASecretNotStored_ListsBoth_AndBothSavedTogetherAreAccepted_TheConnectionStaysRemovable()
    {
        await using var g = await McpStart(SeedMix);
        var items = await ReadyNow(g);
        Assert.Equal(["S", "P_TOKEN"], KeysOf(EnvItem(items, "mix")));

        await SaveMcpTyped(g, EnvItem(items, "mix")!, new() { ["S"] = "typed-s", ["P_TOKEN"] = "typed-p" });

        Assert.Equal("typed-s", g.R.TargetConnections.Secrets(ConnectionId(g, "MixConn"))["S"]);
        var after = await ReadyNow(g);
        Assert.Null(EnvItem(after, "mix"));
        Assert.False(HasConnectionItem(after, "MixConn"));
        Assert.Equal("removable", Kept(g, "MixConn", "connection"));
    }

    [Fact]
    public async Task AnEmptyPlainVariableBesideASecretAlreadyStored_ListsOnlyThePlainOne()
    {
        await using var g = await McpStart(SeedMix);
        StoreSecret(g, "MixConn", "S", "typed-s");

        var items = await ReadyNow(g);
        Assert.Equal(["P_TOKEN"], KeysOf(EnvItem(items, "mix")));
        await SaveMcpTyped(g, EnvItem(items, "mix")!, new() { ["P_TOKEN"] = "typed-p" });
        Assert.Null(EnvItem(await ReadyNow(g), "mix"));
    }

    [Fact]
    public async Task TwoServersSharingAConnectionThatLacksASecret_OnlyTheOneThatNeedsMoreIsSaved_TheOtherIsUnchanged_AndTheConnectionsItemStays()
    {
        await using var g = await McpStart(r =>
        {
            var shared = r.SrcConn("SharedZ", "secret", MoveRig.FieldsJson(("Z", true, null)));
            r.SrcMcp("one", "npx", "[\"one\"]", env: "[{\"name\":\"A\",\"secret\":true}]", connection: shared);
            r.SrcMcp("two", "npx", "[\"two\"]", env: "[{\"name\":\"A\",\"secret\":true},{\"name\":\"B\",\"secret\":true}]", connection: shared);
        });
        var items = await ReadyNow(g);
        Assert.Equal(["A", "B"], KeysOf(EnvItem(items, "two")));
        var oneBefore = McpRow(g, "one");

        await SaveMcpTyped(g, EnvItem(items, "two")!, new() { ["A"] = "typed-a", ["B"] = "typed-b" });

        Assert.Equal(oneBefore, McpRow(g, "one"));
        Assert.Null(EnvItem(await ReadyNow(g), "two"));
        Assert.True(HasConnectionItem(await ReadyNow(g), "SharedZ"));
    }

    [Fact]
    public async Task WhenOnlyTheConnectionsSecretIsMissing_ThereIsNoItemForTheServer_TheConnectionsItemAsks()
    {
        await using var g = await McpStart(r =>
        {
            var conn = r.SrcConn("OnlyConn", "secret", MoveRig.FieldsJson(("A", true, null)));
            r.SrcMcp("srv", "npx", "[\"s\"]", env: "[{\"name\":\"A\",\"secret\":true}]", connection: conn);
        });
        var items = await ReadyNow(g);
        Assert.Null(EnvItem(items, "srv"));
        Assert.True(HasConnectionItem(items, "OnlyConn"));
    }

    [Fact]
    public async Task AStoreThatCannotAnswer_LeavesTheServersItemAsItWasWritten_AndNothingThrows()
    {
        await using var g = await McpStart(SeedShared3);
        g.R.TargetEngine.ReadyChecklist.Probe = new DependencyProbe(connectionState: (_, _, _) => throw new IOException("the store's file is in use"));

        var now = await g.R.TargetEngine.ReadyChecklistAsync(g.Team, Ct);

        // the item as it was written, without the fields a read adds
        Assert.Single(now, i => i.Subject == TeamReadyChecklist.MadeMcpEnv && i.Name == "srv3");
    }
}
