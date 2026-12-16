using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// The sweep of Needs You: when a deliverable completes or is closed, or a backlog item is archived, the cards waiting
/// on the person go to Done with a trail note, an unanswered question is closed as obsolete (said in the note), each card
/// has one audit line, the Manager gets one summary per deliverable, and the screens are told. Other lanes stay.
/// A real engine over a scripted runner that is never started; messages are appended as the members would publish them.
/// </summary>
public class EndedWorkSweepTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly BusStore _bus;
    private readonly BusEngine _engine;
    private readonly BoardStore _store;
    private readonly BoardService _board;
    private readonly AuditLog _audit;
    private int _changed, _leftOut;

    public EndedWorkSweepTests()
    {
        _bus = new BusStore(_db.ConnectionString);
        _engine = new BusEngine(_bus, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _audit = new AuditLog(_db.ConnectionString);
        _engine.Audit = _audit;
        _store = new BoardStore(_db.ConnectionString);
        _board = new BoardService(_store, _engine) { Changed = () => _changed++, LeftOutChanged = () => _leftOut++ };
        _engine.Board = _board;
        _engine.CreateTeamAsync("payments", ct: Ct).GetAwaiter().GetResult();
        foreach (var name in new[] { "Ada", "Bob", "Cy" }) _engine.AddMemberAsync("payments", name, ct: Ct).GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync();
        _db.Dispose();
    }

    private long Told(string member, long card, long? deliverable = null) =>
        _bus.Append(new NewMessage(MessageTypes.InstructionPrefix + "payments/" + member,
            new JsonObject { ["text"] = "work card " + card, ["card"] = card }.ToJsonString(), "payments/Manager", deliverable)).Seq;

    private CardRow Card(string title, string? item = null) => _store.AddCard("payments", null, item, title, "spec", "queued", Lanes.Todo, null);

    private void Say(string type, string payload, string member, long deliverable) =>
        _bus.Append(new NewMessage(type, payload, "payments/" + member, deliverable));

    /// <summary>A deliverable with Ada blocked, Bob running and Cy's card still queued.</summary>
    private async Task<(long D, CardRow Blocked, CardRow Running, CardRow Queued)> Work()
    {
        var a = Card("Blocked work");
        var b = Card("Running work");
        var c = Card("Queued work");
        var d = Told("Ada", a.Id);
        Told("Bob", b.Id, d);
        Told("Cy", c.Id, d);
        Say(MessageTypes.Blocked, """{"reason":"needs the staging key"}""", "Ada", d);
        Say(MessageTypes.Progress, """{"status":"coding"}""", "Bob", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal(Lanes.NeedsYou, _store.Card(a.Id)!.Lane);
        return (d, a, b, c);
    }

    private async Task<CardRow> OtherBlocked()
    {
        var o = Card("Other deliverable");
        var e = Told("Cy", o.Id);
        Say(MessageTypes.Blocked, """{"reason":"waiting"}""", "Cy", e);
        await _board.ProjectAsync(Ct);
        return _store.Card(o.Id)!;
    }

    private int NeedsYou() => _store.Cards().Count(c => c.Lane == Lanes.NeedsYou);

    private IReadOnlyList<AuditLog.Row> SweepAudit() => [.. _audit.Recent(100).Where(r => r.Method == BoardService.SweepAuditMethod)];

    private IReadOnlyList<Message> Summaries(long d) => [.. _bus.Deliverable(d).Where(m => m.Type == MessageTypes.DeliverableSwept)];

    [Fact]
    public async Task Completed_BlockedCardGoesToDoneWithTheNote_OtherLanesStay()
    {
        var (d, blocked, _, _) = await Work();
        var other = await OtherBlocked();
        Assert.Equal(2, NeedsYou());

        _bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"shipped"}""", "payments/Manager", d));
        await _board.ProjectAsync(Ct);

        var done = _store.Card(blocked.Id)!;
        Assert.Equal(Lanes.Done, done.Lane);
        Assert.Contains(_store.Trail(blocked.Id), t => t.Text == $"closed with deliverable {d}, completed");
        Assert.Equal(1, NeedsYou());
        Assert.Equal(Lanes.NeedsYou, _store.Card(other.Id)!.Lane); // another deliverable's card is not touched
    }

    [Fact]
    public async Task Closed_BlockedCardGoesToDoneWithTheNote_OtherLanesStay()
    {
        var (d, blocked, _, _) = await Work();
        var other = await OtherBlocked();

        _bus.Append(new NewMessage(MessageTypes.DeliverableClosed, """{"reason":"not needed"}""", "payments/Manager", d));
        await _board.ProjectAsync(Ct);

        Assert.Equal(Lanes.Done, _store.Card(blocked.Id)!.Lane);
        Assert.Contains(_store.Trail(blocked.Id), t => t.Text.StartsWith($"closed with deliverable {d}, closed", StringComparison.Ordinal));
        Assert.Equal(1, NeedsYou());
        Assert.Equal(Lanes.NeedsYou, _store.Card(other.Id)!.Lane);
    }

    [Fact]
    public async Task ArchivedItem_StillBlockedCardsOfItGoToDone_OthersStay()
    {
        var item = _store.AddItem("Rate-limit login", "", "payments", "Fix");
        var blocked = Card("Blocked", item.Label);
        var running = Card("Running", item.Label);
        var unrelated = Card("Other item's blocked card", "B999");
        var d = Told("Ada", blocked.Id);
        Told("Bob", running.Id, d);
        var e = Told("Cy", unrelated.Id);
        Say(MessageTypes.Blocked, """{"reason":"waiting"}""", "Ada", d);
        Say(MessageTypes.Progress, """{"status":"coding"}""", "Bob", d);
        Say(MessageTypes.Blocked, """{"reason":"waiting"}""", "Cy", e);
        await _board.ProjectAsync(Ct);
        Assert.Equal(2, NeedsYou());

        await _board.DispatchAsync("backlog.archive", new JsonObject { ["id"] = item.Id }, Ct);

        Assert.Equal(Lanes.Done, _store.Card(blocked.Id)!.Lane);
        Assert.Contains(_store.Trail(blocked.Id), t => t.Text == "closed: backlog item archived");
        Assert.Equal(Lanes.InProgress, _store.Card(running.Id)!.Lane);
        Assert.Equal(Lanes.NeedsYou, _store.Card(unrelated.Id)!.Lane);
        Assert.Equal(1, NeedsYou());
        Assert.Single(SweepAudit());
    }

    [Fact]
    public async Task UnansweredAsk_IsClosedAsObsolete_AndTheNoteSaysSo()
    {
        var a = Card("Asks");
        var d = Told("Ada", a.Id);
        Say(MessageTypes.NeedsDecision, """{"question":"MIT or Apache?"}""", "Ada", d);
        await _board.ProjectAsync(Ct);
        Assert.Equal(Lanes.NeedsYou, _store.Card(a.Id)!.Lane);
        Assert.Single(await _engine.OpenDecisionsAsync("payments", Ct));

        _bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", "payments/Manager", d));
        await _board.ProjectAsync(Ct);

        Assert.Equal(Lanes.Done, _store.Card(a.Id)!.Lane);
        Assert.Contains(_store.Trail(a.Id), t => t.Text.Contains("closed as obsolete", StringComparison.Ordinal));
        Assert.Empty(await _engine.OpenDecisionsAsync("payments", Ct));
        Assert.Empty(await _engine.OldDecisionsAsync("payments", Ct));
        Assert.Contains(_bus.Deliverable(d), m => m.Type == MessageTypes.DecisionObsolete);
        Assert.Contains("closed as obsolete", Assert.Single(SweepAudit()).Outcome);
    }

    [Fact]
    public async Task OneAuditLinePerCard_AndOneManagerSummaryPerDeliverable()
    {
        var a = Card("One");
        var b = Card("Two");
        var d = Told("Ada", a.Id);
        Told("Bob", b.Id, d);
        Say(MessageTypes.Blocked, """{"reason":"x"}""", "Ada", d);
        Say(MessageTypes.Blocked, """{"reason":"y"}""", "Bob", d);
        await _board.ProjectAsync(Ct);

        _bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", "payments/Manager", d));
        await _board.ProjectAsync(Ct);
        await _board.ProjectAsync(Ct); // reading again adds nothing

        Assert.Equal(2, SweepAudit().Count);
        Assert.Equal([a.Id, b.Id], SweepAudit().Select(r => long.Parse(AuditLog.ParseTarget(r.Target)["card"])).Order());
        var summary = Assert.Single(Summaries(d));
        Assert.Equal(MessageTypes.HostSource, summary.Source);
        Assert.Contains("closed 2 cards", summary.Payload);
        // The summary is no instruction: nothing is queued for the Manager and the deliverable stays ended.
        Assert.DoesNotContain(_bus.Deliverable(d), m => m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) && m.Source == MessageTypes.HostSource);
    }

    [Fact]
    public async Task TheScreensAreTold_WhenCardsAreSwept()
    {
        var (d, _, _, _) = await Work();
        var changed = _changed;
        var leftOut = _leftOut;

        _bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", "payments/Manager", d));
        await _board.ProjectAsync(Ct);

        Assert.True(_changed > changed);
        Assert.True(_leftOut > leftOut);
    }

    [Fact]
    public async Task NothingToSweep_WritesNoAuditLineAndNoSummary()
    {
        var a = Card("Fine");
        var d = Told("Ada", a.Id);
        Say(MessageTypes.Progress, """{"status":"coding"}""", "Ada", d);
        await _board.ProjectAsync(Ct);

        _bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", "payments/Manager", d));
        await _board.ProjectAsync(Ct);

        Assert.Empty(SweepAudit());
        Assert.Empty(Summaries(d));
    }
}
