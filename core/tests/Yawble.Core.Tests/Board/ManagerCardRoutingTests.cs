using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// The Manager's reports go only to its own card of their deliverable: never to an old Manager card of another
/// deliverable left in Needs You. Its card ends with its deliverable (completed or closed), failed or blocked too, while
/// a member's card waiting on the person keeps today's rule. A Manager run that ends without a hand-back (agent.completed
/// with no handedBack, as BusEngine writes it for a Manager) is its normal end, never "failed".
/// Fakes only: the projector fed hand-made messages shaped like BusEngine's.
/// </summary>
public class ManagerCardRoutingTests
{
    private long _seq = 500;
    private DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private Message M(string type, object payload, string source, long deliverable) =>
        Raw(type, JsonSerializer.Serialize(payload), source, deliverable);

    private Message Raw(string type, string payloadJson, string source, long deliverable)
    {
        _now = _now.AddMinutes(1);
        return new(++_seq, type, payloadJson, source, deliverable, null, 0, _now);
    }

    /// <summary>The person starting a deliverable for the Manager: it makes the Manager's card of it.</summary>
    private Message PersonToManager(string text, long deliverable) =>
        Raw("agent.instruction.payments/Manager", new JsonObject { ["text"] = text }.ToJsonString(), MessageTypes.PersonSource, deliverable);

    private Message Tell(string member, string text, long deliverable) =>
        Raw("agent.instruction.payments/" + member, new JsonObject { ["text"] = text }.ToJsonString(), "payments/Manager", deliverable);

    /// <summary>A Manager run's end as BusEngine writes it: handedBack null (only a member's run says it), exit -1 when killed after its answer.</summary>
    private const string ManagerRunEnded = """{"runId":7,"items":1,"reason":null,"failureClass":null,"run":{"exitCode":-1},"handedBack":null,"wake":null,"blocked":[],"activity":null}""";

    private static (TempDb Db, BoardStore Store, BoardProjector P) Board()
    {
        var db = new TempDb().WithTeams("payments");
        var store = new BoardStore(db.ConnectionString);
        return (db, store, new BoardProjector(store));
    }

    /// <summary>The Manager's card of deliverable A, failed in Needs You.</summary>
    private CardRow FailedManagerCard(BoardStore store, BoardProjector p, long a)
    {
        p.Apply(PersonToManager("Plan the payments work", a));
        p.Apply(M(MessageTypes.Failed, new { reason = "the model crashed", failureClass = FailureClasses.Failed }, "payments/Manager", a));
        var card = store.CardOf("payments", "Manager", a)!;
        Assert.Equal("failed", card.Status);
        Assert.Equal(Lanes.NeedsYou, card.Lane);
        return card;
    }

    [Fact]
    public void TheManagerWorkingAnotherDeliverable_NeverTouchesItsOldFailedCard()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var old = FailedManagerCard(store, p, 10);
        var trail = store.Trail(old.Id).Count;

        // Deliverable 11: the Manager has no card of its own in it; it tells a member, reports, ends without a
        // hand-back, then a run of it fails.
        p.Apply(Tell("DeveloperPriya", "Fix the bug", 11));
        p.Apply(M(MessageTypes.Progress, new { status = "planning cards" }, "payments/Manager", 11));
        p.Apply(Raw(MessageTypes.Completed, ManagerRunEnded, "payments/Manager", 11));
        p.Apply(M(MessageTypes.Blocked, new { reason = "waiting" }, "payments/Manager", 11));
        p.Apply(M(MessageTypes.Failed, new { reason = "the runner failed", failureClass = FailureClasses.Failed }, "payments/Manager", 11));
        p.Apply(M(MessageTypes.Failed, new { reason = "idle", failureClass = FailureClasses.Idle }, "payments/Manager", 11));

        var after = store.Card(old.Id)!;
        Assert.Equal(old.Status, after.Status);
        Assert.Equal(old.Lane, after.Lane);
        Assert.Equal(old.UpdatedAt, after.UpdatedAt);
        Assert.Equal(trail, store.Trail(old.Id).Count);
        Assert.Null(store.CardOf("payments", "Manager", 11));
        // The member's card of 11 is untouched by the Manager's reports.
        var priya = store.CardOf("payments", "DeveloperPriya", 11)!;
        Assert.Equal("queued", priya.Status);
        Assert.Equal(["told"], store.Trail(priya.Id).Select(t => t.Kind));
        // The Manager's time in 11 is card-less work of 11.
        Assert.Contains(store.LooseTimeline(11), l => l.Member == "Manager");
    }

    [Fact]
    public void AMemberWithNoCardInTheDeliverable_WritesNoLineOnItsOpenCard()
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(Tell("DeveloperPriya", "Fix the bug", 20));
        var card = store.CardOf("payments", "DeveloperPriya", 20)!;
        p.Apply(M(MessageTypes.Progress, new { status = "on it" }, "payments/DeveloperPriya", 21));
        var after = store.Card(card.Id)!;
        Assert.Equal(card.Status, after.Status);
        Assert.DoesNotContain(store.Trail(card.Id), t => t.Kind == "progress" && t.Text == "on it");
    }

    [Theory]
    [InlineData(MessageTypes.Failed)]
    [InlineData(MessageTypes.Blocked)]
    public void CompletingTheDeliverable_SendsTheManagersLoudCardToDone_AMembersBlockedCardGoesToo(string loud)
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(PersonToManager("Plan the payments work", 30));
        p.Apply(M(loud, new { reason = "stuck", failureClass = FailureClasses.Failed }, "payments/Manager", 30));
        var manager = store.CardOf("payments", "Manager", 30)!;
        Assert.Equal(Lanes.NeedsYou, manager.Lane);
        p.Apply(Tell("DeveloperPriya", "Fix the bug", 30));
        p.Apply(M(MessageTypes.Blocked, new { reason = "needs a host" }, "payments/DeveloperPriya", 30));

        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, "payments/Manager", 30));

        var m = store.Card(manager.Id)!;
        Assert.Equal(Lanes.Done, m.Lane);
        Assert.Equal("done", m.Status);
        Assert.Equal("completed", m.EndedHow);
        Assert.Contains(store.Trail(manager.Id), t => t.Kind == "deliverable done");
        var priya = store.CardOf("payments", "DeveloperPriya", 30)!;
        Assert.Equal(Lanes.Done, priya.Lane);
        Assert.Equal("done", priya.Status);
    }

    [Fact]
    public void ClosingTheDeliverable_SendsTheManagersFailedCardToDone()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = FailedManagerCard(store, p, 40);
        p.Apply(Tell("DeveloperPriya", "Fix the bug", 40));
        p.Apply(M(MessageTypes.Blocked, new { reason = "needs a host" }, "payments/DeveloperPriya", 40));

        p.Apply(M(MessageTypes.DeliverableClosed, new { reason = "not needed" }, MessageTypes.PersonSource, 40));

        var m = store.Card(card.Id)!;
        Assert.Equal(Lanes.Done, m.Lane);
        Assert.Equal("closed", m.EndedHow);
        // A member's waiting card goes to Done on a close, as before.
        Assert.Equal(Lanes.Done, store.CardOf("payments", "DeveloperPriya", 40)!.Lane);
    }

    [Fact]
    public void AManagerRunEndedWithoutAHandback_DoesNotMakeItsCardFailed()
    {
        var (db, store, p) = Board();
        using var _ = db;
        p.Apply(PersonToManager("Plan the payments work", 50));
        p.Apply(M(MessageTypes.Progress, new { status = "planning" }, "payments/Manager", 50));
        p.Apply(Raw(MessageTypes.Completed, ManagerRunEnded, "payments/Manager", 50));

        var card = store.CardOf("payments", "Manager", 50)!;
        Assert.NotEqual("failed", card.Status);
        Assert.NotEqual(Lanes.NeedsYou, card.Lane);
        Assert.Contains(store.Trail(card.Id), t => t.Kind == "run ended" && t.Text == "run ended (no hand-back, exit -1)");

        // A real failure of a Manager run still says failed, on its own deliverable's card.
        p.Apply(M(MessageTypes.Failed, new { reason = "the model crashed", failureClass = FailureClasses.Failed }, "payments/Manager", 50));
        Assert.Equal("failed", store.Card(card.Id)!.Status);
    }
}
