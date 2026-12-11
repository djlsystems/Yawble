using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// backlog.edit's body and team: absent or null keeps the old value, blank text empties the body and clears the team,
/// text sets it, and another type is refused. A blank title still keeps the old title.
/// </summary>
public class BacklogEditBlankFieldTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-bedit-").FullName;
    private BusEngine _bus = null!;
    private BoardService _board = null!;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<JsonObject> Call(string method, JsonObject p) => (await _board.DispatchAsync(method, p, Ct))!.AsObject();

    private async Task<long> Item(string body = "The spec text", string? team = "alpha")
    {
        var p = new JsonObject { ["title"] = "Fix the login form", ["body"] = body, ["type"] = "Fix" };
        if (team is not null) p["team"] = team;
        return (await Call("backlog.add", p))["id"]!.GetValue<long>();
    }

    private async Task<JsonObject> Edit(long id, JsonObject fields)
    {
        fields["id"] = id;
        return await Call("backlog.edit", fields);
    }

    /// <summary>The item as backlog.item and as the backlog list show it.</summary>
    private async Task<(JsonObject Detail, JsonObject Listed)> ReadBack(long id)
    {
        var detail = await Call("backlog.item", new JsonObject { ["id"] = id });
        var items = (await _board.DispatchAsync("backlog.list", new JsonObject(), Ct))!.AsArray();
        var listed = items.Single(i => i!["id"]!.GetValue<long>() == id)!.AsObject();
        return (detail, listed);
    }

    private static string? Text(JsonObject o, string key) => o[key]?.GetValue<string>();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankBody_EmptiesTheSpec_AndReadsBackEmpty(string blank)
    {
        var id = await Item();

        var edited = await Edit(id, new JsonObject { ["body"] = blank });

        Assert.Equal("", Text(edited, "body"));
        var (detail, listed) = await ReadBack(id);
        Assert.Equal("", Text(detail, "body"));
        Assert.Equal("", Text(listed, "body"));
        Assert.Equal("alpha", Text(detail, "team")); // the team is untouched
        Assert.Equal("Fix the login form", Text(detail, "title"));
    }

    [Fact]
    public async Task AnAbsentBody_AndANullBody_EachKeepTheText()
    {
        var id = await Item();

        await Edit(id, new JsonObject { ["title"] = "Renamed" });
        Assert.Equal("The spec text", Text((await ReadBack(id)).Detail, "body"));

        await Edit(id, new JsonObject { ["body"] = null });
        var (detail, listed) = await ReadBack(id);
        Assert.Equal("The spec text", Text(detail, "body"));
        Assert.Equal("The spec text", Text(listed, "body"));
    }

    [Fact]
    public async Task ABodyWithText_IsSetAsItCame()
    {
        var id = await Item();

        await Edit(id, new JsonObject { ["body"] = "  New spec\n" });

        Assert.Equal("  New spec\n", Text((await ReadBack(id)).Detail, "body"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ABlankTeam_ClearsTheTeam(string blank)
    {
        var id = await Item();

        var edited = await Edit(id, new JsonObject { ["team"] = blank });

        Assert.Null(Text(edited, "team"));
        var (detail, listed) = await ReadBack(id);
        Assert.Null(Text(detail, "team"));
        Assert.Null(Text(listed, "team"));
        Assert.Equal("The spec text", Text(detail, "body")); // the body is untouched
    }

    [Fact]
    public async Task AnAbsentTeam_AndANullTeam_EachKeepIt_AndTextSetsIt()
    {
        var id = await Item();

        await Edit(id, new JsonObject { ["title"] = "Renamed" });
        Assert.Equal("alpha", Text((await ReadBack(id)).Detail, "team"));

        await Edit(id, new JsonObject { ["team"] = null });
        Assert.Equal("alpha", Text((await ReadBack(id)).Detail, "team"));

        await Edit(id, new JsonObject { ["team"] = "beta" });
        Assert.Equal("beta", Text((await ReadBack(id)).Detail, "team"));
    }

    public static TheoryData<string, string> WrongTypes() => new()
    {
        { "body", "12" }, { "body", "true" }, { "body", "{\"a\":1}" }, { "body", "[\"x\"]" },
        { "team", "12" }, { "team", "false" }, { "team", "{}" }, { "team", "[]" },
    };

    [Theory]
    [MemberData(nameof(WrongTypes))]
    public async Task AWrongType_ForBodyOrTeam_IsRefused_AndNothingChanges(string field, string json)
    {
        var id = await Item();

        var e = await Assert.ThrowsAsync<RpcException>(() => Edit(id, new JsonObject { ["title"] = "Renamed", [field] = JsonNode.Parse(json) }));

        Assert.Equal("bad_params", e.Code);
        Assert.Contains(field, e.Message);
        var (detail, _) = await ReadBack(id);
        Assert.Equal("Fix the login form", Text(detail, "title"));
        Assert.Equal("The spec text", Text(detail, "body"));
        Assert.Equal("alpha", Text(detail, "team"));

        // The same call with text in the field passes.
        await Edit(id, new JsonObject { ["title"] = "Renamed", [field] = "text" });
        Assert.Equal("text", Text((await ReadBack(id)).Detail, field));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankTitle_KeepsTheOldTitle(string blank)
    {
        var id = await Item();

        await Edit(id, new JsonObject { ["title"] = blank });

        Assert.Equal("Fix the login form", Text((await ReadBack(id)).Detail, "title"));
    }

    [Fact]
    public async Task AConciergeEdit_OfTheTitleOnly_KeepsTheBodyAndTheTeam()
    {
        var id = await Item();
        var git = new ConciergeGit(new HostGit(Path.Combine(_root, "empty.gitconfig")), new PersonGitPush(globalConfig: Path.Combine(_root, "test.gitconfig")));
        var actions = new ConciergeActions(_bus,
            (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()),
            (m, p, ct) => _board.DispatchAsync(m, p, ct),
            git, (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([]), new ConfirmationBook(),
            turn: new ConciergeTurn("c1", byPerson: true, remote: false));

        var said = await actions.TryCallAsync("backlog_edit", new JsonObject { ["item"] = BoardStore.Label(id), ["title"] = "Renamed by the Concierge" }, Ct);

        Assert.StartsWith("ok:", said);
        var (detail, _) = await ReadBack(id);
        Assert.Equal("Renamed by the Concierge", Text(detail, "title"));
        Assert.Equal("The spec text", Text(detail, "body"));
        Assert.Equal("alpha", Text(detail, "team"));
    }
}
