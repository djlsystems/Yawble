using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A plain field or variable that had no value on the old computer does not hold its item, saved through the real <c>integrations.connectionSave</c> and
/// <c>integrations.mcpSave</c> with the parameters the Ready box sends; one whose value the move left out does.
/// </summary>
public partial class TeamMoveReadyTests
{
    private static readonly string OpenValue = "A" + "C" + string.Concat(Enumerable.Repeat("3c", 16));

    private static JsonObject? ConnectionItem(List<JsonObject> items, string name) =>
        items.SingleOrDefault(i => i["what"]?.GetValue<string>() == "connection" && i["name"]!.GetValue<string>() == name);

    /// <summary>What the Ready box sends for a Connection item: every field the row has, the typed values in their place.</summary>
    private static async Task SaveConnectionTyped(McpMove g, JsonObject item, Dictionary<string, string> typed)
    {
        var id = item["id"]!.GetValue<long>();
        var row = ((JsonArray)(await g.R.TargetIntegrations.DispatchAsync("integrations.connections", new JsonObject(), Ct))!).Select(n => n!.AsObject()).Single(c => c["id"]!.GetValue<long>() == id);
        JsonObject secrets = new();
        JsonArray fields = new();
        foreach (var f in row["fields"]!.AsArray())
        {
            string key = f!["key"]!.GetValue<string>(), label = f["label"]!.GetValue<string>();
            if (f["secret"]!.GetValue<bool>())
            {
                if (typed.TryGetValue(key, out var s)) secrets[key] = s;
                fields.Add(new JsonObject { ["key"] = key, ["label"] = label, ["secret"] = true });
            }
            else fields.Add(new JsonObject { ["key"] = key, ["label"] = label, ["secret"] = false, ["value"] = typed.TryGetValue(key, out var v) ? v : f["shown"]?.GetValue<string>() ?? "" });
        }
        await g.R.TargetIntegrations.DispatchAsync("integrations.connectionSave", new JsonObject { ["id"] = id, ["name"] = row["name"]!.GetValue<string>(), ["fields"] = fields, ["secrets"] = secrets }, Ct);
    }

    private static void SeedEmpty(MoveRig r)
    {
        var key = r.SrcConn("Key", "secret", MoveRig.FieldsJson(("zone", false, ""), ("blank", false, "  "), ("sid", false, OpenValue), ("token", true, null)));
        r.SrcApi("Key API", "https://key.example.com", key);
        r.SrcMcp("srv", "npx", "[\"s\"]", env: $"[{{\"name\":\"ZONE\",\"value\":\"\",\"secret\":false}},{{\"name\":\"SID\",\"value\":\"{OpenValue}\",\"secret\":false}},{{\"name\":\"T\",\"secret\":true}}]");
    }

    [Fact]
    public async Task AConnectionItem_ListsTheOpenFieldsOnly_AndEndsWhenTheyAreSaved_WithTheOthersStillEmpty()
    {
        await using var g = await McpStart(SeedEmpty);
        var item = ConnectionItem(await ReadyNow(g), "Key")!;
        Assert.Equal(["sid", "token"], KeysOf(item));
        Assert.DoesNotContain("zone", item["fix"]!.GetValue<string>());

        await SaveConnectionTyped(g, item, new() { ["token"] = "typed-token" });
        // the value the move left out is still asked for
        item = ConnectionItem(await ReadyNow(g), "Key")!;
        Assert.Equal(["sid"], KeysOf(item));

        await SaveConnectionTyped(g, item, new() { ["sid"] = OpenValue });
        Assert.Null(ConnectionItem(await ReadyNow(g), "Key"));
        Assert.Equal("removable", Kept(g, "Key", "connection"));
    }

    [Fact]
    public async Task AnMcpItem_ListsTheOpenVariablesOnly_AndEndsWhenTheyAreSaved_WithTheOtherStillEmpty()
    {
        await using var g = await McpStart(SeedEmpty);
        var item = EnvItem(await ReadyNow(g), "srv")!;
        Assert.Equal(["SID", "T"], KeysOf(item));

        await SaveMcpTyped(g, item, new() { ["T"] = "typed-t" });
        item = EnvItem(await ReadyNow(g), "srv")!;
        Assert.Equal(["SID"], KeysOf(item));

        await SaveMcpTyped(g, item, new() { ["SID"] = OpenValue });
        Assert.Null(EnvItem(await ReadyNow(g), "srv"));
        Assert.Equal("removable", Kept(g, "srv", "mcp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"move\":true}")]
    [InlineData("not json")]
    public async Task AnItemWithoutTheNamesOfTheOpenFields_AsksForEachEmptyOne(string stored)
    {
        await using var g = await McpStart(SeedEmpty);
        g.R.Target("UPDATE team_ready_items SET link_entry = $e WHERE kind = 'secret'", ("$e", stored));
        var items = await ReadyNow(g);
        Assert.Equal(["zone", "blank", "sid", "token"], KeysOf(ConnectionItem(items, "Key")));
        Assert.Equal(["ZONE", "SID", "T"], KeysOf(EnvItem(items, "srv")));
    }
}
