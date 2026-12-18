using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A card whose member finished (handback or completed) but that is not in Done carries <c>waiting</c> on board.list
/// (default and cleared pages) and board.card: the Manager's review, or the team's resume first when the team is paused.
/// </summary>
public class BoardWaitingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Hint = "A card moves to Done after the Manager reviews the hand-back and a tester passes it.";

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public BoardStore Store { get; private set; } = null!;
        public BoardService Service { get; private set; } = null!;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner());
            await rig.Bus.StartAsync(Ct);
            await rig.Bus.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
            await rig.Bus.CreateTeamAsync("billing", "Manager", "claude", null, Ct);
            rig.Store = new BoardStore(rig.Db.ConnectionString);
            rig.Service = new BoardService(rig.Store, rig.Bus);
            return rig;
        }

        public async Task<JsonObject> Call(string method, object p) =>
            (await Service.DispatchAsync(method, JsonSerializer.SerializeToNode(p)!.AsObject(), Ct))!.AsObject();

        public async Task<JsonNode?> Listed(long id, object? p = null) =>
            (await Call("board.list", p ?? new { }))["cards"]!.AsArray().Single(c => c!["id"]!.GetValue<long>() == id)!.AsObject()["waiting"];

        public async Task<JsonNode?> Detail(long id) => (await Call("board.card", new { id }))["waiting"];

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
        }
    }

    private static void AssertWaiting(JsonNode? w, string kind, string label, string hint)
    {
        var o = Assert.IsType<JsonObject>(w);
        Assert.Equal(kind, o["kind"]!.GetValue<string>());
        Assert.Equal(label, o["label"]!.GetValue<string>());
        Assert.Equal(hint, o["hint"]!.GetValue<string>());
    }

    [Fact]
    public async Task HandedBackCard_InToDoAndInProgress_WaitsOnTheReview_OrOnResumeWhenItsTeamIsPaused()
    {
        await using var rig = await Rig.StartAsync();
        var todo = rig.Store.AddCard("payments", "Ann", null, "pay todo", "", "handback", Lanes.Todo, null);
        var doing = rig.Store.AddCard("payments", "Bob", null, "pay doing", "", "handback", Lanes.InProgress, null);
        var running = rig.Store.AddCard("billing", "Cid", null, "bill doing", "", "handback", Lanes.InProgress, null);

        foreach (var id in new[] { todo.Id, doing.Id })
        {
            AssertWaiting(await rig.Listed(id), "review", "Handed back, waiting for the Manager's review", Hint);
            AssertWaiting(await rig.Detail(id), "review", "Handed back, waiting for the Manager's review", Hint);
        }

        await rig.Bus.PauseTeamAsync("payments", Ct);
        foreach (var id in new[] { todo.Id, doing.Id })
        {
            AssertWaiting(await rig.Listed(id), "review-paused", "Handed back, waiting for the Manager (team paused)", Hint + " Resume team to let the Manager run.");
            AssertWaiting(await rig.Listed(id, new { team = "payments" }), "review-paused", "Handed back, waiting for the Manager (team paused)",
                Hint + " Resume team to let the Manager run.");
            AssertWaiting(await rig.Detail(id), "review-paused", "Handed back, waiting for the Manager (team paused)", Hint + " Resume team to let the Manager run.");
        }
        // Another team, still running: its own card waits on the review only.
        AssertWaiting(await rig.Listed(running.Id), "review", "Handed back, waiting for the Manager's review", Hint);
    }

    [Fact]
    public async Task CompletedCard_SaysTheRunFinished()
    {
        await using var rig = await Rig.StartAsync();
        var card = rig.Store.AddCard("billing", "Cid", null, "bill done run", "", "completed", Lanes.InProgress, null);
        AssertWaiting(await rig.Listed(card.Id), "review", "Run finished, waiting for the Manager's review", Hint);

        await rig.Bus.PauseTeamAsync("billing", Ct);
        AssertWaiting(await rig.Listed(card.Id), "review-paused", "Run finished, waiting for the Manager (team paused)", Hint + " Resume team to let the Manager run.");
        AssertWaiting(await rig.Detail(card.Id), "review-paused", "Run finished, waiting for the Manager (team paused)", Hint + " Resume team to let the Manager run.");
    }

    [Fact]
    public async Task DoneCard_AndCardsStillWorking_WaitOnNothing()
    {
        await using var rig = await Rig.StartAsync();
        var done = rig.Store.AddCard("payments", "Ann", null, "handed back and passed", "", "handback", Lanes.Done, null);
        var finished = rig.Store.AddCard("payments", "Ann", null, "finished", "", "completed", Lanes.Done, null);
        var runningCard = rig.Store.AddCard("payments", "Bob", null, "working", "", "running", Lanes.InProgress, null);
        var queued = rig.Store.AddCard("payments", "Cid", null, "queued", "", "queued", Lanes.Todo, null);
        await rig.Bus.PauseTeamAsync("payments", Ct);

        foreach (var id in new[] { done.Id, finished.Id, runningCard.Id, queued.Id })
        {
            var listed = (await rig.Call("board.list", new { }))["cards"]!.AsArray().Single(c => c!["id"]!.GetValue<long>() == id)!.AsObject();
            Assert.True(listed.ContainsKey("waiting")); // always on the wire, null when nothing is waited on
            Assert.Null(listed["waiting"]);
            Assert.Null(await rig.Detail(id));
        }

        // A cleared page carries it too (Done cards: null).
        Assert.Equal(1, (await rig.Call("board.clearDone", new { ids = new[] { done.Id } }))["cleared"]!.GetValue<int>());
        var cleared = (await rig.Call("board.list", new { cleared = true }))["cards"]!.AsArray().Single()!.AsObject();
        Assert.True(cleared.ContainsKey("waiting"));
        Assert.Null(cleared["waiting"]);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("closed")]
    [InlineData("expired")]
    public async Task CardOfAnEndedDeliverable_NotInDone_SaysItWasLeftOut(string how)
    {
        await using var rig = await Rig.StartAsync();
        var handed = rig.Store.AddCard("payments", "Ann", null, "handed", "", "handback", Lanes.InProgress, 7);
        var blocked = rig.Store.AddCard("payments", "Bob", null, "blocked", "", "blocked", Lanes.NeedsYou, 7);
        var done = rig.Store.AddCard("payments", "Cid", null, "done", "", "done", Lanes.Done, 7);
        rig.Store.EndCardsOf(7, how, "2026-12-17T10:00:00.000Z");

        var label = $"Left out when deliverable 7 {how}";
        foreach (var id in new[] { handed.Id, blocked.Id })
        {
            AssertLeftOut(await rig.Listed(id), label, how);
            AssertLeftOut(await rig.Detail(id), label, how);
        }
        Assert.Null(await rig.Listed(done.Id));

        // A paused team does not change it: the card is not waiting on a review.
        await rig.Bus.PauseTeamAsync("payments", Ct);
        AssertLeftOut(await rig.Listed(handed.Id), label, how);
    }

    [Fact]
    public async Task CardOfAnOpenDeliverable_StillWaitsOnTheReview()
    {
        await using var rig = await Rig.StartAsync();
        var card = rig.Store.AddCard("payments", "Ann", null, "handed", "", "handback", Lanes.InProgress, 8);
        rig.Store.EndCardsOf(9, "completed", "2026-12-17T10:00:00.000Z"); // another deliverable ended
        AssertWaiting(await rig.Listed(card.Id), "review", "Handed back, waiting for the Manager's review", Hint);
    }

    private static void AssertLeftOut(JsonNode? w, string label, string how)
    {
        var o = Assert.IsType<JsonObject>(w);
        Assert.Equal("left-out", o["kind"]!.GetValue<string>());
        Assert.Equal(label, o["label"]!.GetValue<string>());
        Assert.Equal(how, o["how"]!.GetValue<string>());
        Assert.Equal(7, o["deliverable"]!.GetValue<long>());
        Assert.False(string.IsNullOrWhiteSpace(o["hint"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("handback", "todo", false, "review")]
    [InlineData("completed", "blocked", true, "review-paused")]
    [InlineData("handback", "done", true, null)]
    [InlineData("blocked", "blocked", false, null)]
    [InlineData("failed", "in-progress", false, null)]
    [InlineData("", "todo", false, null)]
    public void Waiting_OnlyForAFinishedCardNotInDone(string status, string lane, bool paused, string? kind)
    {
        var w = BoardService.Waiting(status, lane, paused);
        Assert.Equal(kind, w?["kind"]?.GetValue<string>());
    }
}
