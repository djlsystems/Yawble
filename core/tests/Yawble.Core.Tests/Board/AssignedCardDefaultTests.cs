using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// The Manager's tell with a card puts that card into the member's run: progress, blocked and hand-back without a card
/// default to it, a given card overrides it (and is still checked), and the run's prompt says which card it is on.
/// </summary>
public class AssignedCardDefaultTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();

    public async ValueTask DisposeAsync()
    {
        await Task.CompletedTask;
        _db.Dispose();
    }

    private static long? CardOf(Message m) => BoardProjector.NamedCardId(JsonNode.Parse(m.Payload) as JsonObject);

    [Fact]
    public async Task TheAssignedCard_IsInTheRun_DefaultsWhenOmitted_AndAGivenCardOverrides()
    {
        var runner = new ScriptedRunner();
        var store = new BoardStore(_db.ConnectionString);
        var assigned = store.AddCard("payments", null, null, "Assigned", "spec", "queued", Lanes.Todo, null);
        var other = store.AddCard("payments", null, null, "Other", "spec", "queued", Lanes.Todo, null);
        store.Save(store.Card(other.Id)! with { Member = "Ada" });
        long? runCard = null;
        string? prompt = null;
        var sent = new List<Message>();
        runner.On("payments/Manager", async (run, ct) =>
        {
            if (run.Items.Count == 1 && run.Prompt.Contains("assign it")) await run.TellAsync("Ada", "work the card", assigned.Id, ct);
            return RunResult.Ok;
        });
        runner.On("payments/Ada", async (run, ct) =>
        {
            runCard = run.Card;
            prompt = TeamPrompt.For(run);
            sent.Add(await run.ProgressAsync("omitted", ct));
            sent.Add(await run.BlockedAsync("omitted", null, ct));
            sent.Add(await run.ProgressAsync("given", other.Id, ct));
            sent.Add(await run.HandbackAsync("omitted", ct));
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(new BusStore(_db.ConnectionString), runner, new BusOptions { IdleOffer = false, StallWatch = false });
        engine.Board = new BoardService(store, engine);
        await engine.CreateTeamAsync("payments", ct: Ct);
        await engine.AddMemberAsync("payments", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        store.Save(store.Card(assigned.Id)! with { Member = "Ada" });
        await engine.PersonTellAsync("payments", "Manager", "assign it", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

        Assert.Equal(assigned.Id, runCard);
        Assert.Contains($"pass card {assigned.Id} with blocked, progress and handback", prompt);
        Assert.Equal(4, sent.Count);
        Assert.Equal(assigned.Id, CardOf(sent[0]));
        Assert.Equal(assigned.Id, CardOf(sent[1]));
        Assert.Equal(other.Id, CardOf(sent[2]));
        Assert.Equal(assigned.Id, CardOf(sent[3]));
    }

    [Fact]
    public async Task ARunWithoutACard_HasNone_AndSaysNothingInThePrompt()
    {
        var runner = new ScriptedRunner();
        long? runCard = -1;
        string? prompt = null;
        runner.On("payments/Ada", (run, ct) =>
        {
            runCard = run.Card;
            prompt = TeamPrompt.For(run);
            return Task.FromResult(RunResult.Ok);
        });
        await using var engine = new BusEngine(new BusStore(_db.ConnectionString), runner, new BusOptions { IdleOffer = false, StallWatch = false });
        await engine.CreateTeamAsync("payments", ct: Ct);
        await engine.AddMemberAsync("payments", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        var root = await engine.PersonTellAsync("payments", "Manager", "plan", ct: Ct);
        await engine.PersonTellAsync("payments", "Ada", "work", root.Seq, Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
        Assert.Null(runCard);
        Assert.DoesNotContain("You are on card", prompt);
    }
}
