using Yawble.Core.Board;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>Open work is not stranded: an agent change wakes the team's idle open deliverables in place, and a deliverable is not completed with work left.</summary>
public class StrandedWorkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BusOptions Options => new() { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false };

    private static async Task<(TempDb Db, BusEngine Engine, BoardStore Board)> Team(ScriptedRunner runner)
    {
        var db = new TempDb();
        var engine = new BusEngine(db.OpenStore(), runner, Options);
        var board = new BoardStore(db.ConnectionString);
        engine.Board = new BoardService(board, engine);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        return (db, engine, board);
    }

    private static async Task<MemberRow> AdaOf(BusEngine engine) =>
        (await engine.AllMemberRowsAsync(Ct)).Single(m => m.Team == "Alpha" && m.Name == "Ada");

    // ---------------------------------------------------------------- the agent-change wake

    [Fact]
    public async Task ChangingAMembersModel_WakesTheOpenDeliverableNobodyWorks_InPlace()
    {
        var runner = new ScriptedRunner();
        var (db, engine, _) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship the report", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            var before = runner.Admitted.Count;
            var ada = await AdaOf(engine);

            await engine.UpdateMemberAsync(ada.Id, ada.Cli, "", "another-model", "default", Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");

            using var store = db.OpenStore();
            var thread = store.Deliverable(root.Seq);
            var wake = Assert.Single(thread, m => m.Payload.Contains(BusEngine.AgentChangeWakeMarker));
            Assert.Equal(MessageTypes.InstructionPrefix + "Alpha/Manager", wake.Type);
            Assert.Contains("Ada moved from", Payload.Field(wake, "text"));
            Assert.Contains("another-model", Payload.Field(wake, "text"));
            Assert.Equal(root.Seq, wake.CorrelationId); // the same deliverable, no new one
            Assert.True(runner.Admitted.Count > before, "the Manager ran again");
            Assert.Equal("Alpha/Manager", runner.Admitted[^1].Member.Qualified);
        }
    }

    [Fact]
    public async Task AgentChangeWake_SkipsADeliverableThatEndedOrWaitsOnThePerson_AndDoesNotWakeTwice()
    {
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            if (run.Items.Any(i => i.Payload.Contains("ask me")))
                await run.NeedsDecisionAsync("Approve the plan?", ct);
            else if (run.Items.Any(i => i.Payload.Contains("finish")))
                await run.DeliverableCompleteAsync("finished", ct);
            return RunResult.Ok;
        });
        var (db, engine, _) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var asking = await engine.PersonTellAsync("Alpha", "Manager", "ask me first", ct: Ct);
            var ended = await engine.PersonTellAsync("Alpha", "Manager", "finish it", ct: Ct);
            var plain = await engine.PersonTellAsync("Alpha", "Manager", "just look", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            var ada = await AdaOf(engine);

            // Two changes in a row (a bulk change): the deliverable is woken by the first; the second finds the wake waiting or done.
            await engine.UpdateMemberAsync(ada.Id, ada.Cli, "", "m1", "default", Ct);
            await engine.UpdateMemberAsync(ada.Id, ada.Cli, "", "m2", "default", Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");

            using var store = db.OpenStore();
            Assert.DoesNotContain(store.Deliverable(asking.Seq), m => m.Payload.Contains(BusEngine.AgentChangeWakeMarker));
            Assert.DoesNotContain(store.Deliverable(ended.Seq), m => m.Payload.Contains(BusEngine.AgentChangeWakeMarker));
            Assert.Contains(store.Deliverable(plain.Seq), m => m.Payload.Contains(BusEngine.AgentChangeWakeMarker));
        }
    }

    [Fact]
    public async Task ChangingNothingButTheInstructions_WakesNothing()
    {
        var (db, engine, _) = await Team(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "look at it", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            var ada = await AdaOf(engine);
            await engine.UpdateMemberAsync(ada.Id, ada.Cli, "new instructions", ada.Model, ada.Credential, Ct);
            using var store = db.OpenStore();
            Assert.DoesNotContain(store.Deliverable(root.Seq), m => m.Payload.Contains(BusEngine.AgentChangeWakeMarker));
        }
    }

    [Fact]
    public async Task ATellToTheManager_CanJoinAnOpenDeliverable()
    {
        var (db, engine, _) = await Team(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "first", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            var added = await engine.PersonTellAsync("Alpha", "Manager", "agents changed, resume", root.Seq, Ct);
            Assert.Equal(root.Seq, added.CorrelationId);
        }
    }

    // ---------------------------------------------------------------- the completion gate

    [Fact]
    public async Task Completion_IsRefusedWhileTheItemsCardsAreNotDone_AndGoesThroughOnceTheyAre()
    {
        string? first = null, second = null;
        long cardId = 0;
        BoardStore? boardRef = null;
        var linked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            await linked.Task.WaitAsync(ct); // the item and card are tied to the deliverable first
            try { await run.DeliverableCompleteAsync("all delivered", ct); }
            catch (BusRefusal e) { first = e.Code + ": " + e.Message; }
            var card = boardRef!.Card(cardId)!;
            boardRef.Save(card with { Lane = Lanes.Done, Status = "done" });
            try { await run.DeliverableCompleteAsync("all delivered, nothing remaining", ct); second = "accepted"; }
            catch (BusRefusal e) { second = e.Code + ": " + e.Message; }
            return RunResult.Ok;
        });
        var (db, engine, board) = await Team(runner);
        boardRef = board;
        using (db)
        await using (engine)
        {
            var item = board.AddItem("The report", "spec", "Alpha");
            cardId = board.AddCard("Alpha", "Ada", item.Label, "Write it", "", "queued", Lanes.Todo, null).Id;
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "do the item", ct: Ct);
            board.SaveItem(item with { DispatchedTeam = "Alpha", DispatchedDeliverable = root.Seq });
            board.Save(board.Card(cardId)! with { Deliverable = root.Seq });
            linked.SetResult();
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            Assert.StartsWith("work_left:", first);
            Assert.Contains($"card {cardId}", first);
            Assert.Equal("accepted", second);
            using var store = db.OpenStore();
            Assert.Contains(store.Deliverable(root.Seq), m => m.Type == MessageTypes.DeliverableCompleted);
        }
    }

    [Theory]
    [InlineData("Done. Still open: the web UI and the browser-revoke kind", true)]
    [InlineData("Built it. SQL tests not run.", true)]
    [InlineData("Needs a host run to confirm", true)]
    [InlineData("Remaining: the docs", true)]
    [InlineData("Everything is delivered, nothing remaining", false)]
    [InlineData("Delivered with no work left to do... all tested", false)]
    [InlineData("All delivered and verified", false)]
    public void TheCompletionText_ListingOpenWork_IsFound(string text, bool listsOpenWork) =>
        Assert.Equal(listsOpenWork, CompletionGate.OpenWorkLine(text) is not null);

    [Fact]
    public async Task Completion_ListingOpenWork_IsRefused_UnlessItSaysPartiallyDone()
    {
        string? refused = null; Message? partial = null;
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            try { await run.DeliverableCompleteAsync("Delivered. Still open: the web UI.", ct); }
            catch (BusRefusal e) { refused = e.Code; }
            partial = await run.DeliverableCompleteAsync("Partially done: the core is in. Still open: the web UI.", ct);
            return RunResult.Ok;
        });
        var (db, engine, _) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "do it", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            Assert.Equal("work_left", refused);
            Assert.NotNull(partial);
            using var store = db.OpenStore();
            var done = Assert.Single(store.Deliverable(root.Seq), m => m.Type == MessageTypes.DeliverableCompleted);
            Assert.Contains("\"partial\":true", done.Payload);
        }
    }
}
