using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// The Concierge's backlog_edit through the real BoardService: a blank body empties the spec, a blank team clears it
/// (without looking the team up), and a field left out or given as null keeps its old value.
/// </summary>
public class ConciergeBacklogEditTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-cbedit-").FullName;
    private BusEngine _bus = null!;
    private BoardService _board = null!;
    private ConciergeActions _actions = null!;
    private readonly List<string> _boardCalls = [];

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        await _bus.CreateTeamAsync("beta", "Manager", "claude", null, Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
        var git = new ConciergeGit(new HostGit(Path.Combine(_root, "empty.gitconfig")), new PersonGitPush(globalConfig: Path.Combine(_root, "test.gitconfig")));
        _actions = new ConciergeActions(_bus,
            (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()),
            (m, p, ct) => { _boardCalls.Add(m); return _board.DispatchAsync(m, p, ct); },
            git, (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([]), new ConfirmationBook(),
            turn: new ConciergeTurn("c1", byPerson: true, remote: false));
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<long> Item()
    {
        var added = await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = "Fix the login form", ["body"] = "The spec text", ["team"] = "alpha", ["type"] = "Fix" }, Ct);
        return added!["id"]!.GetValue<long>();
    }

    /// <summary>backlog_edit on <paramref name="id"/> with <paramref name="fields"/>; a refusal reads "REFUSED: ...".</summary>
    private async Task<string> Edit(long id, JsonObject fields)
    {
        fields["item"] = BoardStore.Label(id);
        try { return await _actions.TryCallAsync("backlog_edit", fields, Ct) ?? "not an action tool"; }
        catch (ArgumentException e) { return "REFUSED: " + e.Message; }
    }

    private async Task<(string? Title, string? Body, string? Team)> ReadBack(long id)
    {
        var o = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!.AsObject();
        return (o["title"]?.GetValue<string>(), o["body"]?.GetValue<string>(), o["team"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankBody_EmptiesTheSpec_AndKeepsTheTeam(string blank)
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["body"] = blank }));

        Assert.Equal(("Fix the login form", "", "alpha"), await ReadBack(id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ABlankTeam_ClearsTheTeam_WithoutLookingItUp_AndKeepsTheBody(string blank)
    {
        var id = await Item();

        // A lookup of a blank name would be refused ("there is no team ''"): the edit passing shows it was not looked up.
        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["team"] = blank }));

        Assert.Equal(("Fix the login form", "The spec text", null), await ReadBack(id));
    }

    [Fact]
    public async Task ATitleOnly_KeepsTheBodyAndTheTeam()
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["title"] = "Renamed" }));

        Assert.Equal(("Renamed", "The spec text", "alpha"), await ReadBack(id));
    }

    [Fact]
    public async Task ANullBodyAndTeam_KeepThem()
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["title"] = "Renamed", ["body"] = null, ["team"] = null }));

        Assert.Equal(("Renamed", "The spec text", "alpha"), await ReadBack(id));
    }

    [Fact]
    public async Task OnlyNullFields_AreRefusedAsNothingToEdit()
    {
        var id = await Item();

        Assert.Contains("give a new title, body, team or type", await Edit(id, new JsonObject { ["body"] = null, ["team"] = null }));

        Assert.Empty(_boardCalls);
        Assert.Equal(("Fix the login form", "The spec text", "alpha"), await ReadBack(id));
    }

    [Fact]
    public async Task TextSetsTheBodyAsItCame_AndATeamNameResolvesToTheTeam()
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["body"] = "  New spec\n", ["team"] = " BETA " }));

        Assert.Equal(("Fix the login form", "  New spec\n", "beta"), await ReadBack(id));
    }

    [Fact]
    public async Task AnUnknownTeam_IsRefused_AndNothingChanges()
    {
        var id = await Item();

        Assert.Contains("there is no team 'nope'", await Edit(id, new JsonObject { ["title"] = "Renamed", ["team"] = "nope" }));

        Assert.Empty(_boardCalls);
        Assert.Equal(("Fix the login form", "The spec text", "alpha"), await ReadBack(id));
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

        Assert.Equal($"REFUSED: '{field}' must be text", await Edit(id, new JsonObject { ["title"] = "Renamed", [field] = JsonNode.Parse(json) }));

        Assert.Empty(_boardCalls);
        Assert.Equal(("Fix the login form", "The spec text", "alpha"), await ReadBack(id));

        // The same call with text in the field passes.
        Assert.StartsWith("ok:", await Edit(id, new JsonObject { ["title"] = "Renamed", [field] = field == "team" ? "beta" : "text" }));
    }

    [Fact]
    public void TheToolDescription_SaysHowToEmptyAndHowToKeep()
    {
        var edit = ConciergeActions.Tools().Single(t => t!["name"]?.GetValue<string>() == "backlog_edit")!.ToJsonString();

        Assert.Contains("empties the spec", edit);
        Assert.Contains("removes the team", edit);
        Assert.Contains("leave it out to keep", edit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void ABlankTeam_HasTheSameConfirmationScopeAsNoTeam(string blank) =>
        Assert.Equal(ConfirmationBook.ScopeOf(null, null), ConfirmationBook.ScopeOf(blank, null));
}
