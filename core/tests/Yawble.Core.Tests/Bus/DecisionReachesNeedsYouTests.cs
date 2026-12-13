using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// Every needs_decision that returns ok is open for the person: it shows in Needs you (the open questions every reader
/// uses), counts in the team's status and the overview, and is posted once as a Concierge Update, by a watch that covers
/// it or, with none, in the newest chat about the team. Only an answer settles it: a nudge of the deliverable, or any
/// other later tell in the person's name (a host or tool ask's outcome, a host task's result), does not.
/// </summary>
public sealed class DecisionReachesNeedsYouTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Chat = "chat-1";

    private readonly TempDb _db = new();
    private readonly ScriptedRunner _runner = new();
    private BusEngine _engine = null!;
    private ConciergeStore _concierge = null!;
    private ConciergeService _service = null!;
    private long _teamId;

    private async Task StartAsync(bool bindConcierge = true)
    {
        _engine = new BusEngine(_db.OpenStore(), _runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await _engine.CreateTeamAsync("Alpha", ct: Ct);
        await _engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        _teamId = (await _engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
        _concierge = new ConciergeStore(_db.ConnectionString);
        _concierge.Create(Chat, "Release", "claude", _teamId);
        _service = new ConciergeService(_concierge, _engine, (_, _) => throw new InvalidOperationException("no turn runs here"),
            new Yawble.Core.Launch.RunRegistry(), new AppEvents(), (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult("claude"), agentResolver: null);
        if (bindConcierge) _engine.DecisionRaised = d => _service.PostDecisionUpdate(d);
        await _engine.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        _db.Dispose();
    }

    private Task Quiet(string what) => Wait.UntilAsync(() => _engine.IsQuiescentAsync(Ct), what);

    private static DecisionAsk Ask(string summary) =>
        DecisionAsk.Parse(null, summary, new JsonArray(new JsonObject { ["label"] = "Fix now", ["reply"] = "FIX NOW" },
            new JsonObject { ["label"] = "Ship", ["reply"] = "SHIP" }), "the details", null, null, null);

    private IReadOnlyList<ConciergeMessageRow> Updates() =>
        _concierge.Messages(Chat).Where(m => m.Role == "update" && m.Text.Contains("needs your decision", StringComparison.Ordinal)).ToList();

    /// <summary>The question is open in Needs you, the team's status, the overview's count and the asker's waiting line.</summary>
    private async Task AssertOpen(Message question, string asker)
    {
        var open = await _engine.OpenDecisionsAsync("Alpha", Ct);
        Assert.Contains(open, m => m.Seq == question.Seq);
        var (_, byTeam) = await _engine.TeamsOverviewAsync(Ct);
        Assert.Contains(byTeam["Alpha"], m => m.Seq == question.Seq);
        var status = (await _engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == asker);
        Assert.Equal(question.Seq, status.DecisionId);
        Assert.StartsWith(BusEngine.WaitingOnYou, status.StatusLine);
    }

    [Fact]
    public async Task TheManagersQuestion_ThenANudgeWithANote_StaysInNeedsYou_AndIsPostedOnce()
    {
        // The shape seen in the field: the Manager asks in a deliverable dispatched to it, ends its run; the person then
        // nudges the deliverable adding unrelated work. The question was settled by the nudge and vanished from Needs you.
        Message? asked = null;
        var runs = 0;
        _runner.On("Alpha/Manager", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1) asked = await run.NeedsDecisionAsync(Ask("Fix the product before the merge, or ship now?"), ct);
            return RunResult.Ok;
        });
        await StartAsync();
        var root = await _engine.PersonTellAsync("Alpha", "Manager", "Backlog item B1 is dispatched to your team.", ct: Ct);
        await Quiet("the Manager asked");
        Assert.NotNull(asked);
        await AssertOpen(asked, "Manager");
        Assert.Single(Updates());

        await _engine.NudgeDeliverableAsync("Alpha", root.Seq, "Add one more merge blocker: a lint error.", Ct);
        await Quiet("the Manager ran after the nudge");
        Assert.Equal(2, runs);

        await AssertOpen(asked, "Manager");
        using (var store = _db.OpenStore())
            Assert.Equal(asked.Seq, DeliverableIdleness.OpenQuestion(store.Deliverable(root.Seq))?.Seq);
        Assert.Single(Updates());

        // The person's answer settles it.
        await _engine.PersonAnswerAsync("Alpha", "Manager", "FIX NOW", asked.Seq, ct: Ct);
        await Quiet("the Manager ran after the answer");
        Assert.DoesNotContain(await _engine.OpenDecisionsAsync("Alpha", Ct), m => m.Seq == asked.Seq);
    }

    [Fact]
    public async Task AMembersQuestion_ThenALaterTellInThePersonsName_StaysInNeedsYou_UntilAnswered()
    {
        Message? asked = null;
        var runs = 0;
        _runner.On("Alpha/Ada", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1) asked = await run.NeedsDecisionAsync(Ask("Which port should the service use?"), ct);
            return RunResult.Ok;
        });
        await StartAsync();
        var root = await _engine.PersonTellAsync("Alpha", "Ada", "set the service up", ct: Ct);
        await Quiet("Ada asked");
        Assert.NotNull(asked);
        await AssertOpen(asked, "Ada");

        // A host task's result or an ask's outcome reaches the member as a tell in the person's name, in the same deliverable.
        await _engine.PersonTellAsync("Alpha", "Ada", "The program you asked for finished: exit code 0.", root.Seq, Ct);
        await Quiet("Ada ran after the program's result");

        await AssertOpen(asked, "Ada");
        Assert.Single(Updates());

        await _engine.PersonAnswerAsync("Alpha", "Ada", "8080", asked.Seq, ct: Ct);
        await Quiet("Ada ran after the answer");
        Assert.Empty(await _engine.OpenDecisionsAsync("Alpha", Ct));
        Assert.Null((await _engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "Ada").DecisionId);
    }

    [Fact]
    public async Task TheSameQuestionAskedByTwoRuns_IsSettledByOneAnswer()
    {
        var asked = new List<Message>();
        _runner.On("Alpha/Ada", async (run, ct) =>
        {
            var q = await run.NeedsDecisionAsync(Ask("Which port should the service use?"), ct);
            lock (asked) asked.Add(q);
            return RunResult.Ok;
        });
        await StartAsync();
        var root = await _engine.PersonTellAsync("Alpha", "Ada", "set the service up", ct: Ct);
        await Quiet("Ada asked");
        await _engine.PersonTellAsync("Alpha", "Ada", "carry on", root.Seq, Ct);
        await Quiet("Ada asked again");
        Assert.Equal(2, asked.Count);
        Assert.Equal(2, (await _engine.OpenDecisionsAsync("Alpha", Ct)).Count);
        Assert.Equal(2, Updates().Count); // one per question

        _runner.On("Alpha/Ada", (_, _) => Task.FromResult(RunResult.Ok));
        await _engine.PersonAnswerAsync("Alpha", "Ada", "8080", asked[1].Seq, ct: Ct);
        await Quiet("Ada ran after the answer");
        Assert.Empty(await _engine.OpenDecisionsAsync("Alpha", Ct));
    }

    [Fact]
    public async Task AQuestionAWatchCovers_IsPostedOnceByTheWatch_NotAgain()
    {
        Message? asked = null;
        _runner.On("Alpha/Ada", async (run, ct) =>
        {
            asked = await run.NeedsDecisionAsync(Ask("Which port should the service use?"), ct);
            return RunResult.Ok;
        });
        await StartAsync();
        _concierge.AddWatch(Chat, "Alpha", null, "the team's work", false, await _engine.MaxSeqAsync(Ct), DateTimeOffset.UtcNow.AddHours(1));
        await _engine.PersonTellAsync("Alpha", "Ada", "set the service up", ct: Ct);
        await Quiet("Ada asked");
        Assert.NotNull(asked);
        Assert.Empty(Updates()); // the watch posts it

        await new ConciergeWatcher(_concierge, _engine).PollAsync(Ct);
        var update = Assert.Single(Updates());
        Assert.Contains($"question {asked.Seq}", update.Text);
    }

    [Fact]
    public async Task AMembersQuestionInTheManagersDeliverable_ReachesNeedsYou_AndIsPostedOnce()
    {
        Message? asked = null;
        _runner.On("Alpha/Ada", async (run, ct) =>
        {
            asked = await run.NeedsDecisionAsync("Which port should the service use?", ct);
            return RunResult.Ok;
        });
        await StartAsync();
        var root = await _engine.PersonTellAsync("Alpha", "Manager", "plan it", ct: Ct);
        await Quiet("the Manager ran");
        await _engine.PersonTellAsync("Alpha", "Ada", "work card 7", root.Seq, Ct);
        await Quiet("Ada asked");
        Assert.NotNull(asked);
        Assert.Equal(root.Seq, asked.CorrelationId);
        await AssertOpen(asked, "Ada");
        Assert.Single(Updates());
    }

    [Theory]
    [InlineData(Yawble.Core.Board.Lanes.Done)]
    [InlineData(Yawble.Core.Board.Lanes.InProgress)]
    public void AQuestionOnAPlacedCard_PutsItInNeedsYou(string placedIn)
    {
        _db.WithTeams("Alpha");
        var store = new Yawble.Core.Board.BoardStore(_db.ConnectionString);
        var p = new Yawble.Core.Board.BoardProjector(store);
        var card = store.AddCard("Alpha", null, null, "Rewrite the test", "spec", "queued", Yawble.Core.Board.Lanes.Todo, 50);
        var at = new DateTimeOffset(2026, 12, 9, 3, 46, 0, TimeSpan.Zero);
        p.Apply(new Message(1, "agent.instruction.Alpha/Ada", new JsonObject { ["text"] = "work card", ["card"] = card.Id }.ToJsonString(),
            "Alpha/Manager", 50, null, 0, at));
        store.Save(store.Card(card.Id)! with { Lane = placedIn, Placed = true });
        store.AddTrail(card.Id, "Manager", "moved", "Moved", at.AddMinutes(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));

        p.Apply(new Message(2, MessageTypes.NeedsDecision, new JsonObject { ["question"] = "Fix now or ship?" }.ToJsonString(), "Alpha/Ada", 50, null, 0, at.AddMinutes(2)));

        var c = store.Card(card.Id)!;
        Assert.Equal(("needs-decision", Yawble.Core.Board.Lanes.NeedsYou), (c.Status, c.Lane));
    }
}
