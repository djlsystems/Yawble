using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>Cards belong to their backlog item wherever the work happens: the item's own deliverable completes with them.</summary>
public class CrossDeliverableCardsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool Says(RunContext run, string text) => run.Items.Any(i => i.Payload.Contains(text));

    private static async Task<(TempDb Db, BusEngine Engine, BoardStore Board)> Team(ScriptedRunner runner)
    {
        var db = new TempDb();
        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        var board = new BoardStore(db.ConnectionString);
        engine.Board = new BoardService(board, engine);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        return (db, engine, board);
    }

    /// <summary>The item's own deliverable (open), then other work under which the item's card is, then the other work declared; the plan answer.</summary>
    private static async Task<(long Own, long Other, string? Planned, IReadOnlyList<Message> OwnThread, IReadOnlyList<Message> OtherThread)> Run(
        string cardLane, bool plan, bool secondCardOpen = false)
    {
        var linked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? planned = null;
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            if (!Says(run, "other work")) return RunResult.Ok;
            await linked.Task.WaitAsync(ct);
            if (plan) planned = await run.Engine.Board!.BoardToolAsync(run, new JsonObject { ["action"] = "plan", ["title"] = "More", ["item"] = "B001" }, ct);
            else await run.DeliverableCompleteAsync("the card is delivered here", ct);
            return RunResult.Ok;
        });
        var (db, engine, board) = await Team(runner);
        using (db)
        await using (engine)
        {
            var item = board.AddItem("The item", "spec", "Alpha");
            await engine.StartAsync(Ct);
            var own = await engine.PersonTellAsync("Alpha", "Manager", "do the item", ct: Ct);
            board.SaveItem(item with { DispatchedTeam = "Alpha", DispatchedDeliverable = own.Seq });
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            var other = await engine.PersonTellAsync("Alpha", "Manager", "other work", ct: Ct);
            board.AddCard("Alpha", "Ada", item.Label, "The card", "", "done", cardLane, other.Seq);
            if (secondCardOpen) board.AddCard("Alpha", null, item.Label, "Another card", "", "queued", Lanes.Todo, own.Seq);
            linked.SetResult();
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            using var store = db.OpenStore();
            return (own.Seq, other.Seq, planned, store.Deliverable(own.Seq), store.Deliverable(other.Seq));
        }
    }

    [Fact]
    public async Task ItemsCardsDoneUnderAnotherDeliverable_CompleteTheItemsOwn_CitingWhereTheyLanded()
    {
        var r = await Run(Lanes.Done, plan: false);
        Assert.Contains(r.OtherThread, m => m.Type == MessageTypes.DeliverableCompleted);
        var own = Assert.Single(r.OwnThread, m => m.Type == MessageTypes.DeliverableCompleted);
        Assert.Contains($"completed under deliverable {r.Other}", Payload.Field(own, "delivered"));
        Assert.Contains("B001", Payload.Field(own, "delivered"));
    }

    [Fact]
    public async Task TheItemsOwnDeliverable_StaysOpen_WhileAnotherCardOfTheItemIsNotDone()
    {
        var r = await Run(Lanes.Done, plan: false, secondCardOpen: true);
        Assert.Contains(r.OtherThread, m => m.Type == MessageTypes.DeliverableCompleted);
        Assert.DoesNotContain(r.OwnThread, m => m.Type == MessageTypes.DeliverableCompleted);
    }

    [Fact]
    public async Task PlanningAnItemsCardsUnderAnotherDeliverable_Warns()
    {
        var r = await Run(Lanes.Todo, plan: true);
        Assert.StartsWith("ok: planned card", r.Planned);
        Assert.Contains($"B001 is deliverable {r.Own}'s item", r.Planned);
        Assert.DoesNotContain(r.OwnThread, m => m.Type == MessageTypes.DeliverableCompleted);
    }
}
