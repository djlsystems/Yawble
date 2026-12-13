using System.Text.Json;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A transcript rate limit does not fail the card or move it. A usage limit, the same class without that phrase, still does.
/// </summary>
public class TranscriptRateCardTests
{
    private long _seq = 100;
    private const string Reason = "rate limited; next run no sooner than 2026-11-09 03:30:00 UTC";

    private Message M(string type, object payload) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), "payments/DeveloperPriya", 7, null, 0, DateTimeOffset.UtcNow);

    private Message Tell(string text) =>
        new(++_seq, "agent.instruction.payments/DeveloperPriya", JsonSerializer.Serialize(new { text }), "payments/Manager", 7, null, 0, DateTimeOffset.UtcNow);

    [Fact]
    public void ATranscriptRateLimitLeavesTheCardWhereItWas_AndTheTrailIsTheReason()
    {
        var (db, store, p) = Open();
        using var _ = db;
        var card = Running(p, store);
        p.Apply(M(MessageTypes.Failed, new { reason = Reason, failureClass = FailureClasses.Rate }));
        var stayed = store.Card(card.Id)!;
        Assert.Equal(("running", Lanes.InProgress, false), (stayed.Status, stayed.Lane, stayed.Placed));
        var line = Assert.Single(store.Trail(card.Id), t => t.Kind == "rate limited");
        Assert.Equal(Reason, line.Text);
        Assert.DoesNotContain(store.Trail(card.Id), t => t.Kind == "failed");
    }

    [Fact]
    public void APlacedCardStaysInItsLane()
    {
        var (db, store, p) = Open();
        using var _ = db;
        var card = Running(p, store);
        store.Save(store.Card(card.Id)! with { Lane = Lanes.Done, Placed = true, Status = "running" });
        p.Apply(M(MessageTypes.Failed, new { reason = Reason, failureClass = FailureClasses.Rate }));
        var stayed = store.Card(card.Id)!;
        Assert.Equal(("running", Lanes.Done, true), (stayed.Status, stayed.Lane, stayed.Placed));
        Assert.Contains(store.Trail(card.Id), t => t.Kind == "rate limited" && t.Text == Reason);
    }

    [Fact]
    public void APhraseThatOnlyContainsTheWords_IsNotAFailureEither()
    {
        var (db, store, p) = Open();
        using var _ = db;
        var card = Running(p, store);
        const string reason = "stopped: rate limited while the model answered";
        p.Apply(M(MessageTypes.Failed, new { reason, failureClass = FailureClasses.Rate }));
        Assert.Equal(("running", Lanes.InProgress), (store.Card(card.Id)!.Status, store.Card(card.Id)!.Lane));
        Assert.Contains(store.Trail(card.Id), t => t.Text == reason && t.Kind == "rate limited");
    }

    [Fact]
    public void AUsageLimitFailureStillFailsTheCard()
    {
        var (db, store, p) = Open();
        using var _ = db;
        var card = Running(p, store);
        const string reason = "the model's usage limit was reached; it said to come back at 2026-11-09 03:30 UTC";
        p.Apply(M(MessageTypes.Failed, new { reason, failureClass = FailureClasses.Rate }));
        Assert.Equal(("failed", Lanes.NeedsYou), (store.Card(card.Id)!.Status, store.Card(card.Id)!.Lane));
        Assert.Contains(store.Trail(card.Id), t => t.Kind == "failed" && t.Text == reason);
    }

    [Fact]
    public void ADifferentCaseOrADifferentClass_StillFailsTheCard()
    {
        var (db, store, p) = Open();
        using var _ = db;
        var card = Running(p, store);
        p.Apply(M(MessageTypes.Failed, new { reason = Reason.Replace("rate limited", "Rate Limited"), failureClass = FailureClasses.Rate }));
        Assert.Equal(("failed", Lanes.NeedsYou), (store.Card(card.Id)!.Status, store.Card(card.Id)!.Lane));

        var (db2, store2, p2) = Open();
        using var __ = db2;
        var other = Running(p2, store2);
        p2.Apply(M(MessageTypes.Failed, new { reason = Reason, failureClass = FailureClasses.Failed }));
        Assert.Equal(("failed", Lanes.NeedsYou), (store2.Card(other.Id)!.Status, store2.Card(other.Id)!.Lane));
    }

    private (TempDb Db, BoardStore Store, BoardProjector P) Open()
    {
        var db = new TempDb().WithTeams("payments");
        var store = new BoardStore(db.ConnectionString);
        return (db, store, new BoardProjector(store));
    }

    private CardRow Running(BoardProjector p, BoardStore store)
    {
        p.Apply(Tell("Build it"));
        var card = Assert.Single(store.Cards("payments"));
        p.Apply(M(MessageTypes.Progress, new { status = "writing" }));
        Assert.Equal(("running", Lanes.InProgress), (store.Card(card.Id)!.Status, store.Card(card.Id)!.Lane));
        return store.Card(card.Id)!;
    }
}
