using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A member's progress, blocked and hand-back may name the card they are about (payload card). The board puts the report
/// on that card when it exists, is the team's and is the member's; otherwise on the newest open card as before, and says so
/// on that card's trail. The tool refuses a card that is not the member's, so nothing is stored and no card moves.
/// </summary>
public class NamedCardReportTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly BusStore _bus;
    private readonly BusEngine _engine;
    private readonly BoardStore _store;
    private readonly BoardService _board;

    public NamedCardReportTests()
    {
        _bus = new BusStore(_db.ConnectionString);
        _engine = new BusEngine(_bus, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _store = new BoardStore(_db.ConnectionString);
        _board = new BoardService(_store, _engine);
        _engine.Board = _board;
        _engine.CreateTeamAsync("payments", ct: Ct).GetAwaiter().GetResult();
        foreach (var name in new[] { "Ada", "Bob", "Cy" }) _engine.AddMemberAsync("payments", name, ct: Ct).GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync();
        _db.Dispose();
    }

    private CardRow Card(string title, string team = "payments") => _store.AddCard(team, null, null, title, "spec", "queued", Lanes.Todo, null);

    private long Told(string member, long card) =>
        _bus.Append(new NewMessage(MessageTypes.InstructionPrefix + "payments/" + member,
            new JsonObject { ["text"] = "work card " + card, ["card"] = card }.ToJsonString(), "payments/Manager", null)).Seq;

    private void Say(string type, JsonObject payload, string member, long deliverable) =>
        _bus.Append(new NewMessage(type, payload.ToJsonString(), "payments/" + member, deliverable));

    /// <summary>Ada told card A, then card B (newer, open); a deliverable where she has no card of her own.</summary>
    private (CardRow A, CardRow B, long Elsewhere) Setup()
    {
        var a = Card("Card A");
        var b = Card("Card B");
        Told("Ada", a.Id);
        Told("Ada", b.Id);
        var other = Card("Someone else's");
        var elsewhere = Told("Cy", other.Id);
        return (a, b, elsewhere);
    }

    private bool FellBack(long card) => _store.Trail(card).Any(t => t.Kind == "comment" && t.Text.Contains("could not be used"));

    [Fact]
    public async Task ANamedCard_WinsOverANewerOpenCard()
    {
        var (a, b, d) = Setup();
        Say(MessageTypes.Progress, new JsonObject { ["status"] = "on A", ["card"] = a.Id }, "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal(Lanes.InProgress, _store.Card(a.Id)!.Lane);
        Assert.Equal("queued", _store.Card(b.Id)!.Status);
        Assert.Contains(_store.Trail(a.Id), t => t.Kind == "progress" && t.Text == "on A");
        Assert.DoesNotContain(_store.Trail(b.Id), t => t.Kind == "progress");
        Assert.False(FellBack(a.Id) || FellBack(b.Id));
    }

    [Fact]
    public async Task ProgressWithNoCardInTheDeliverable_WritesNoLineOnAnyOpenCard()
    {
        var (a, b, d) = Setup();
        Say(MessageTypes.Progress, new JsonObject { ["status"] = "working" }, "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal("queued", _store.Card(b.Id)!.Status);
        Assert.DoesNotContain(_store.Trail(b.Id), t => t.Kind == "progress");
        Assert.Equal("queued", _store.Card(a.Id)!.Status);
        Assert.False(FellBack(b.Id));
    }

    [Fact]
    public async Task ANamedBlockedAndHandback_GoToTheNamedCard()
    {
        var (a, b, d) = Setup();
        Say(MessageTypes.Blocked, new JsonObject { ["reason"] = "needs a key", ["card"] = a.Id }, "Ada", d);
        Say(MessageTypes.Handback, new JsonObject { ["delivered"] = "done B", ["card"] = b.Id }, "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal(Lanes.NeedsYou, _store.Card(a.Id)!.Lane);
        Assert.Equal(Lanes.Done, _store.Card(b.Id)!.Lane);
    }

    [Fact]
    public async Task AnotherMembersCard_IsNotUsed_TheOldRuleApplies_AndTheTrailSaysSo()
    {
        var (a, b, d) = Setup();
        var bobs = Card("Bob's card");
        Told("Bob", bobs.Id);
        Say(MessageTypes.Blocked, new JsonObject { ["reason"] = "stuck", ["card"] = bobs.Id }, "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal("queued", _store.Card(bobs.Id)!.Status);
        Assert.DoesNotContain(_store.Trail(bobs.Id), t => t.Kind is "blocked" or "comment");
        Assert.Equal("blocked", _store.Card(b.Id)!.Status);
        Assert.True(FellBack(b.Id));
        Assert.Contains(_store.Trail(b.Id), t => t.Text.Contains($"card {bobs.Id}") && t.Text.Contains("belongs to Bob"));
        Assert.Equal("queued", _store.Card(a.Id)!.Status);
    }

    [Fact]
    public async Task AnotherTeamsCardAndAMissingCard_AreNotUsed()
    {
        var (_, b, d) = Setup();
        var foreign = Card("Other team", "other");
        Say(MessageTypes.Progress, new JsonObject { ["status"] = "x", ["card"] = foreign.Id }, "Ada", d);
        Say(MessageTypes.Progress, new JsonObject { ["status"] = "y", ["card"] = 999999 }, "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal("queued", _store.Card(foreign.Id)!.Status);
        Assert.DoesNotContain(_store.Trail(foreign.Id), t => t.Kind == "progress");
        // A progress line with no usable card and no card in the deliverable writes nothing anywhere.
        Assert.Equal("queued", _store.Card(b.Id)!.Status);
        Assert.DoesNotContain(_store.Trail(b.Id), t => t.Kind is "progress" or "comment");
    }

    // The member was wrongly on card A (an old card it was still told), works on B: naming B leaves A alone.
    [Fact]
    public async Task TheWrongCardScenario_NamingTheRightCard_LeavesTheOtherAlone()
    {
        var (a, b, d) = Setup();
        Say(MessageTypes.Progress, new JsonObject { ["status"] = "A work" }, "Ada", d);
        await _board.ProjectAsync(Ct);
        // Without the id no card moves: the run has no card in its deliverable.
        Assert.Equal("queued", _store.Card(a.Id)!.Status);
        Assert.Equal("queued", _store.Card(b.Id)!.Status);
        Say(MessageTypes.Blocked, new JsonObject { ["reason"] = "A is stuck", ["card"] = a.Id }, "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal("blocked", _store.Card(a.Id)!.Status);
        Assert.Equal("queued", _store.Card(b.Id)!.Status);
        Assert.DoesNotContain(_store.Trail(b.Id), t => t.Kind == "blocked");
    }

    [Fact]
    public async Task TheTool_RefusesAnotherMembersCard_StoresNothing_AndMovesNoCard()
    {
        var runner = new ScriptedRunner();
        var outcomes = new List<string>();
        var bobs = Card("Bob's card");
        var mine = Card("Ada's card");
        runner.On("payments/Ada", async (run, ct) =>
        {
            foreach (var call in new Func<Task>[]
            {
                () => run.BlockedAsync("stuck", null, bobs.Id, ct),
                () => run.ProgressAsync("working", bobs.Id, ct),
                () => run.HandbackAsync("done", bobs.Id, ct),
                () => run.ProgressAsync("working", 999999, ct),
            })
            {
                try { await call(); outcomes.Add("accepted"); }
                catch (BusRefusal e) { outcomes.Add(e.Code + ": " + e.Message); }
            }
            await run.ProgressAsync("mine", mine.Id, ct);
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(new BusStore(_db.ConnectionString), runner, new BusOptions { IdleOffer = false, StallWatch = false });
        var store = new BoardStore(_db.ConnectionString);
        engine.Board = new BoardService(store, engine);
        await engine.StartAsync(Ct);
        store.Save(store.Card(bobs.Id)! with { Member = "Bob" });
        store.Save(store.Card(mine.Id)! with { Member = "Ada" });
        var root = await engine.PersonTellAsync("payments", "Manager", "plan", ct: Ct);
        await engine.PersonTellAsync("payments", "Ada", "work", root.Seq, Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
        Assert.Equal(4, outcomes.Count);
        Assert.All(outcomes, o => Assert.StartsWith("wrong_card: card", o));
        Assert.Contains("belongs to Bob", outcomes[0]);
        Assert.Contains("there is no such card", outcomes[3]);
        await engine.Board.ProjectAsync(Ct);
        Assert.Equal("queued", store.Card(bobs.Id)!.Status);
        Assert.DoesNotContain(store.Trail(bobs.Id), t => t.Kind is "blocked" or "progress" or "handed back");
    }
}
