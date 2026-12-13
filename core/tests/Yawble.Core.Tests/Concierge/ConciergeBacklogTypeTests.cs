using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// A backlog item's type through the Concierge's tools and the paired companion's: backlog_add needs one of the types
/// (any letter case) and refuses anything else before the board is called; backlog_edit changes it or keeps it;
/// backlog_list and backlog_item show it next to the state; both offer it as an enum with each type's meaning.
/// The real BoardService on a temp database; no runner, no network.
/// </summary>
public sealed class ConciergeBacklogTypeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-cbtype-").FullName;
    private BusEngine _bus = null!;
    private BoardService _board = null!;
    private ConciergeActions _actions = null!;
    private readonly List<string> _boardCalls = [];

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
        _bus.Board = _board;
        var git = new ConciergeGit(new HostGit(Path.Combine(_root, "empty.gitconfig")), new PersonGitPush(globalConfig: Path.Combine(_root, "test.gitconfig")));
        _actions = new ConciergeActions(_bus,
            (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()),
            (m, p, ct) => { lock (_boardCalls) _boardCalls.Add(m); return _board.DispatchAsync(m, p, ct); },
            git, (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([]), new ConfirmationBook(),
            turn: new ConciergeTurn("c1", byPerson: true, remote: false));
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>The app's routed path as the Concierge gets it: board.* and backlog.* to the real board, a log of each.</summary>
    private Task<JsonNode?> Route(string method, JsonObject? p, CancellationToken ct)
    {
        lock (_boardCalls) _boardCalls.Add(method);
        return BoardService.Handles(method) ? _board.DispatchAsync(method, p, ct) : Task.FromResult<JsonNode?>(new JsonObject());
    }

    private ConciergeTools Tools(bool remote = false) =>
        new(_bus, new ConciergeStore(_db.ConnectionString), Route, () => null, "c1", null, _actions, remote,
            new ConciergeTurn("c1", byPerson: true, remote: remote));

    private Task<(string Text, bool IsError)> Call(string tool, JsonObject args, bool remote = false) => Tools(remote).CallToolAsync(tool, args, Ct);

    private async Task<JsonArray> Items() => (await _board.DispatchAsync("backlog.list", new JsonObject(), Ct))!.AsArray();

    private async Task<string> TypeOf(long id) => (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!["type"]!.GetValue<string>();

    // ---------------------------------------------------------------- backlog_add

    [Theory]
    [InlineData("Fix", "Fix")]
    [InlineData("feature", "Feature")]
    [InlineData("  INFRASTRUCTURE ", "Infrastructure")]
    [InlineData("Research", "Research")]
    [InlineData("other", "Other")]
    public async Task BacklogAdd_TakesEachType_InAnyLetterCase_AndSaysIt(string given, string stored)
    {
        var (text, isError) = await Call("backlog_add", new JsonObject { ["title"] = "Rate-limit the login", ["type"] = given, ["team"] = "ALPHA" });

        Assert.False(isError, text);
        Assert.StartsWith($"ok: added B001 [{stored}] to the backlog", text);
        var item = Assert.Single(await Items())!;
        Assert.Equal(stored, item["type"]!.GetValue<string>());
        Assert.Equal("alpha", item["team"]!.GetValue<string>());
    }

    public static TheoryData<string> BadTypes() => new()
    {
        """{"title":"t"}""", """{"title":"t","type":null}""", """{"title":"t","type":""}""", """{"title":"t","type":"   "}""",
        """{"title":"t","type":"Bug"}""", """{"title":"t","type":"Fixes"}""", """{"title":"t","type":3}""", """{"title":"t","type":true}""",
        """{"title":"t","type":["Fix"]}""", """{"title":"t","type":{"name":"Fix"}}""",
    };

    [Theory]
    [MemberData(nameof(BadTypes))]
    public async Task BacklogAdd_RefusesAMissingOrUnknownType_BeforeTheBoardIsCalled(string json)
    {
        var (text, isError) = await Call("backlog_add", JsonNode.Parse(json)!.AsObject());

        Assert.True(isError, text);
        Assert.Contains(BacklogTypes.Refusal, text);
        Assert.DoesNotContain("backlog.add", _boardCalls);
        Assert.Empty(await Items());
    }

    [Fact]
    public async Task BacklogAdd_OverTheCloudLink_NeedsTheTypeToo()
    {
        Assert.Contains(BacklogTypes.Refusal, (await Call("backlog_add", new JsonObject { ["title"] = "t" }, remote: true)).Text);
        Assert.Empty(await Items());
        var (text, isError) = await Call("backlog_add", new JsonObject { ["title"] = "t", ["type"] = "Research" }, remote: true);
        Assert.False(isError, text);
        Assert.Equal("Research", Assert.Single(await Items())!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task BacklogAdd_AMissingTitle_IsStillRefusedAsBefore()
    {
        var (text, isError) = await Call("backlog_add", new JsonObject { ["type"] = "Fix" });
        Assert.True(isError);
        Assert.Contains("'title' is required", text);
        Assert.Empty(await Items());
    }

    // ---------------------------------------------------------------- backlog_edit

    private async Task<long> Item(string type = "Fix") =>
        (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = "Rate-limit the login", ["body"] = "spec", ["team"] = "alpha", ["type"] = type }, Ct))!["id"]!.GetValue<long>();

    private async Task<string> Edit(long id, JsonObject fields)
    {
        fields["item"] = BoardStore.Label(id);
        lock (_boardCalls) _boardCalls.Clear();
        try { return await _actions.TryCallAsync("backlog_edit", fields, Ct) ?? "not an action tool"; }
        catch (ArgumentException e) { return "REFUSED: " + e.Message; }
    }

    [Fact]
    public async Task BacklogEdit_ATypeAlone_ChangesIt_AndKeepsTheRest()
    {
        var id = await Item();

        Assert.StartsWith("ok: edited B001", await Edit(id, new JsonObject { ["type"] = " research " }));

        var o = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Equal("Research", o["type"]!.GetValue<string>());
        Assert.Equal("Rate-limit the login", o["title"]!.GetValue<string>());
        Assert.Equal("spec", o["body"]!.GetValue<string>());
        Assert.Equal("alpha", o["team"]!.GetValue<string>());
    }

    [Fact]
    public async Task BacklogEdit_WithoutAType_OrANullOne_KeepsIt()
    {
        var id = await Item("Infrastructure");

        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["title"] = "Renamed" }));
        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["title"] = "Again", ["type"] = null }));

        Assert.Equal("Infrastructure", await TypeOf(id));
    }

    [Theory]
    [InlineData("\"Bug\"")]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    [InlineData("7")]
    [InlineData("false")]
    [InlineData("[\"Fix\"]")]
    public async Task BacklogEdit_AnUnknownType_IsRefused_AndNothingChanges(string json)
    {
        var id = await Item();

        Assert.Equal("REFUSED: " + BacklogTypes.Refusal, await Edit(id, new JsonObject { ["title"] = "Renamed", ["type"] = JsonNode.Parse(json) }));

        Assert.Empty(_boardCalls);
        Assert.Equal("Fix", await TypeOf(id));
    }

    // ---------------------------------------------------------------- backlog_list and backlog_item

    [Fact]
    public async Task BacklogListAndItem_ShowTheTypeNextToTheState()
    {
        await Item("Feature");
        await Item("Other");

        var list = (await Call("backlog_list", [])).Text;
        Assert.Contains("- B001 [pending] [Feature] Rate-limit the login (meant for alpha)", list);
        Assert.Contains("- B002 [pending] [Other] Rate-limit the login", list);

        var shown = (await Call("backlog_item", new JsonObject { ["item"] = "B001" })).Text;
        Assert.StartsWith("B001 [pending] [Feature] Rate-limit the login", shown);
    }

    // ---------------------------------------------------------------- the tool definitions

    private static JsonObject Schema(JsonArray tools, string name) =>
        tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == name)["inputSchema"]!.AsObject();

    private static void OffersTheTypes(JsonObject schema, bool required)
    {
        var type = schema["properties"]!["type"]!.AsObject();
        Assert.Equal("string", type["type"]!.GetValue<string>());
        Assert.Equal(BacklogTypes.All, type["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
        var description = type["description"]!.GetValue<string>();
        Assert.Contains("pick the type that best fits the work", description, StringComparison.OrdinalIgnoreCase);
        foreach (var (name, meaning) in BacklogTypes.Meanings) Assert.Contains($"{name}: {meaning}.", description);
        Assert.Equal(required, schema["required"]!.AsArray().Any(r => r!.GetValue<string>() == "type"));
    }

    [Fact]
    public void TheConciergeOffersTheType_RequiredToAdd_OptionalToEdit()
    {
        var all = ConciergeTools.Definitions(withActions: true);
        OffersTheTypes(Schema(all, "backlog_add"), required: true);
        OffersTheTypes(Schema(all, "backlog_edit"), required: false);
        Assert.Contains("title", Schema(all, "backlog_add")["required"]!.AsArray().Select(r => r!.GetValue<string>()));
    }

    [Fact]
    public void TheCompanionOffersTheSameSchema_AsTheConcierge()
    {
        var concierge = ConciergeTools.Definitions(withActions: true);
        var companion = CompanionTools.Definitions(CompanionLevel.Act);
        foreach (var tool in new[] { "backlog_add", "backlog_edit" })
            Assert.True(JsonNode.DeepEquals(Schema(concierge, tool), Schema(companion, tool)), tool);
        OffersTheTypes(Schema(companion, "backlog_add"), required: true);
    }

    [Fact]
    public async Task APairedCompanion_AddsWithAType_RefusesWithout_AndListsIt()
    {
        var clients = new CompanionClientStore(_db.ConnectionString);
        var service = new CompanionService(_bus, new ConciergeStore(_db.ConnectionString), Route, (_, _) => null, clients,
            new AuditLog(_db.ConnectionString), new AppEvents());
        var client = clients.Add("cc", CompanionLevel.Act, "tester", out _);

        var refused = await service.CallAsync(client, "backlog_add", new JsonObject { ["title"] = "No type" }, Ct);
        Assert.True(refused.IsError, refused.Text);
        Assert.Contains(BacklogTypes.Refusal, refused.Text);
        var unknown = await service.CallAsync(client, "backlog_add", new JsonObject { ["title"] = "Bad type", ["type"] = "Chore" }, Ct);
        Assert.Contains(BacklogTypes.Refusal, unknown.Text);
        Assert.Empty(await Items());

        var added = await service.CallAsync(client, "backlog_add", new JsonObject { ["title"] = "Measure the start time", ["type"] = "research" }, Ct);
        Assert.False(added.IsError, added.Text);
        Assert.Contains("[Research]", added.Text);

        var list = await service.CallAsync(client, "backlog_list", [], Ct);
        Assert.Contains("B001 [pending] [Research] Measure the start time", list.Text);
        var item = await service.CallAsync(client, "backlog_item", new JsonObject { ["item"] = "B001" }, Ct);
        Assert.StartsWith("B001 [pending] [Research] Measure the start time", item.Text);
    }
}
