using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// backlog_edit with arguments parsed from JSON text as a model sends them: other blank forms, both fields blank at once,
/// mixes of a refused field with a blank one, and items that have no team.
/// </summary>
public class ConciergeBacklogEditVerifyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-cbeditv-").FullName;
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

    private async Task<long> Item(string? team = "alpha")
    {
        var o = new JsonObject { ["title"] = "Fix the login form", ["body"] = "The spec text", ["type"] = "Fix" };
        if (team is not null) o["team"] = team;
        var added = await _board.DispatchAsync("backlog.add", o, Ct);
        return added!["id"]!.GetValue<long>();
    }

    /// <summary>backlog_edit with the fields parsed from <paramref name="json"/> (an object without "item").</summary>
    private async Task<string> Edit(long id, string json)
    {
        var fields = JsonNode.Parse(json)!.AsObject();
        fields["item"] = BoardStore.Label(id);
        _boardCalls.Clear();
        try { return await _actions.TryCallAsync("backlog_edit", fields, Ct) ?? "not an action tool"; }
        catch (ArgumentException e) { return "REFUSED: " + e.Message; }
    }

    private async Task<(string? Title, string? Body, string? Team)> ReadBack(long id)
    {
        var o = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!.AsObject();
        return (o["title"]?.GetValue<string>(), o["body"]?.GetValue<string>(), o["team"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"body":"","team":""}""")]
    [InlineData("""{"body":"\t\n ","team":"\r\n"}""")]
    [InlineData("""{"title":"   ","body":" ","team":"  "}""")]
    public async Task BothBlank_EmptyTheSpec_ClearTheTeam_KeepTheTitle(string json)
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, json));

        Assert.Equal(("Fix the login form", "", null), await ReadBack(id));
    }

    [Fact]
    public async Task ParsedNulls_KeepBodyAndTeam_WhenTheTitleChanges()
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, """{"title":"Renamed","body":null,"team":null}"""));

        Assert.Equal(("Renamed", "The spec text", "alpha"), await ReadBack(id));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"body":null,"team":null,"title":null}""")]
    [InlineData("""{"title":"","body":null}""")]
    [InlineData("""{"title":"  ","team":null}""")]
    [InlineData("""{"type":null}""")]
    public async Task NothingToEdit_IsRefused_WithoutABoardCall(string json)
    {
        var id = await Item();

        Assert.Contains("give a new title, body, team or type", await Edit(id, json));

        Assert.Empty(_boardCalls);
        Assert.Equal(("Fix the login form", "The spec text", "alpha"), await ReadBack(id));
    }

    [Theory]
    [InlineData("""{"body":"","team":"nope"}""", "there is no team 'nope'")]
    [InlineData("""{"body":"","team":7}""", "'team' must be text")]
    [InlineData("""{"body":1.5,"team":""}""", "'body' must be text")]
    [InlineData("""{"body":false,"team":"beta"}""", "'body' must be text")]
    [InlineData("""{"body":"new","team":{"name":"beta"}}""", "'team' must be text")]
    [InlineData("""{"body":["a"],"team":null}""", "'body' must be text")]
    public async Task ARefusedField_BesideABlankOrValidOne_SavesNothing(string json, string message)
    {
        var id = await Item();

        Assert.Contains(message, await Edit(id, json));

        Assert.Empty(_boardCalls);
        Assert.Equal(("Fix the login form", "The spec text", "alpha"), await ReadBack(id));
    }

    [Fact]
    public async Task ABlankTeam_OnAnItemWithoutATeam_Passes_AndStaysWithoutATeam()
    {
        var id = await Item(team: null);

        Assert.StartsWith("ok:", await Edit(id, """{"team":" "}"""));

        Assert.Equal(("Fix the login form", "The spec text", null), await ReadBack(id));
    }

    [Fact]
    public async Task ATeam_SetsOneOnAnItemWithout_AndABlankTeamClearsItAgain()
    {
        var id = await Item(team: null);

        Assert.StartsWith("ok:", await Edit(id, """{"team":"alpha"}"""));
        Assert.Equal(("Fix the login form", "The spec text", "alpha"), await ReadBack(id));

        Assert.StartsWith("ok:", await Edit(id, """{"team":""}"""));
        Assert.Equal(("Fix the login form", "The spec text", null), await ReadBack(id));
    }

    [Fact]
    public async Task AnEmptiedSpec_CanBeFilledAgain()
    {
        var id = await Item();

        Assert.StartsWith("ok:", await Edit(id, """{"body":""}"""));
        Assert.StartsWith("ok:", await Edit(id, """{"body":"Back again"}"""));

        Assert.Equal(("Fix the login form", "Back again", "alpha"), await ReadBack(id));
    }

    [Fact]
    public void TheToolSchema_KeepsBodyAndTeamOptionalStrings()
    {
        var edit = ConciergeActions.Tools().Single(t => t!["name"]?.GetValue<string>() == "backlog_edit")!.ToJsonString();

        Assert.Contains("\\u0022\\u0022 empties the spec; leave it out to keep the body", edit.Replace("\\\"", "\\u0022"));
        Assert.Contains("removes the team; leave it out to keep it", edit);
    }

    [Theory]
    [InlineData("\t")]
    [InlineData("\r\n ")]
    public void OtherBlankTeams_HaveTheNoTeamScope(string blank) =>
        Assert.Equal(ConfirmationBook.ScopeOf(null, null), ConfirmationBook.ScopeOf(blank, null));
}
