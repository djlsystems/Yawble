using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A card the Manager or the person moved keeps its lane only until a member's hand-back or finished run newer than the
/// move; then it follows its status (the tester rule still applies). A card placed in Done stays in Done. A completed
/// deliverable puts a placed card with a finished status in Done. Hand-made messages and a temp board database only.
/// </summary>
public class PlacedCardReportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private long _seq = 700;

    private Message M(string type, object payload, string source, long deliverable, int minute) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), source, deliverable, null, 0, T0.AddMinutes(minute));

    private Message Claim(string member, long card, long deliverable, int minute) =>
        new(++_seq, "agent.instruction.payments/" + member, new JsonObject { ["text"] = "work card " + card, ["card"] = card }.ToJsonString(),
            "payments/Manager", deliverable, null, 0, T0.AddMinutes(minute));

    private static (TempDb Db, BoardStore Store, BoardProjector P) Board()
    {
        var db = new TempDb().WithTeams("payments");
        var store = new BoardStore(db.ConnectionString);
        var testers = new HashSet<string>(["TesterWren"], StringComparer.OrdinalIgnoreCase);
        return (db, store, new BoardProjector(store) { TestersOf = team => team == "payments" ? testers : new HashSet<string>() });
    }

    /// <summary>A move as the board saves it: the lane, placed, and a "moved" trail line at that time.</summary>
    private static void Move(BoardStore store, long id, string lane, string who, int minute)
    {
        store.Save(store.Card(id)! with { Lane = lane, Placed = true });
        store.AddTrail(id, who, "moved", "Moved to " + Lanes.All.First(l => l.Id == lane).Label,
            T0.AddMinutes(minute).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static (string Status, string Lane, bool Placed) State(BoardStore store, long id)
    {
        var c = store.Card(id)!;
        return (c.Status, c.Lane, c.Placed);
    }

    [Fact]
    public void TheManagersMoveToInProgress_ThenTheMembersHandBack_PutsTheCardInDone()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 50);
        p.Apply(Claim("DeveloperPriya", card.Id, 50, 0));
        Move(store, card.Id, Lanes.InProgress, "Manager", 1);

        p.Apply(M(MessageTypes.Handback, new { delivered = "fixed on members/developerpriya" }, "payments/DeveloperPriya", 50, 2));

        Assert.Equal(("handback", Lanes.Done, false), State(store, card.Id));
    }

    [Fact]
    public void AMovedTestersCard_ThatTheTesterHasNotTested_StaysOutOfDone_OnSomeoneElsesHandBack()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 51);
        p.Apply(Claim("TesterWren", card.Id, 51, 0));
        p.Apply(Claim("DeveloperPriya", card.Id, 51, 1));
        Move(store, card.Id, Lanes.InProgress, "Manager", 2);

        p.Apply(M(MessageTypes.Handback, new { delivered = "fixed" }, "payments/DeveloperPriya", 51, 3));

        var (status, lane, placed) = State(store, card.Id);
        Assert.Equal(("handback", Lanes.InProgress, false), (status, lane, placed));
        Assert.Contains(store.Trail(card.Id), t => t.Kind == "comment" && t.Text.StartsWith("Not Done yet: TesterWren", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Lanes.InProgress)]
    [InlineData(Lanes.Todo)]
    [InlineData(Lanes.NeedsYou)]
    public void AMovedCard_ThenARunThatEndsWithoutAHandBack_FollowsItsStatus(string movedTo)
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 52);
        p.Apply(Claim("DeveloperPriya", card.Id, 52, 0));
        p.Apply(M(MessageTypes.Progress, new { status = "working" }, "payments/DeveloperPriya", 52, 1));
        Move(store, card.Id, movedTo, "Manager", 2);

        p.Apply(M(MessageTypes.Completed, new { reason = "ok" }, "payments/DeveloperPriya", 52, 3));

        Assert.Equal(("completed", Lanes.Done, false), State(store, card.Id));
    }

    [Fact]
    public void APlacementHolds_WhileNothingNewerThanTheMoveEndsTheWork()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 53);
        p.Apply(Claim("DeveloperPriya", card.Id, 53, 0));
        Move(store, card.Id, Lanes.NeedsYou, "you", 5);
        Assert.Equal(("queued", Lanes.NeedsYou, true), State(store, card.Id));

        // Progress after the move, and a hand-back from before it read late, leave the card where it was put.
        p.Apply(M(MessageTypes.Progress, new { status = "working" }, "payments/DeveloperPriya", 53, 6));
        Assert.Equal(("running", Lanes.NeedsYou, true), State(store, card.Id));
        p.Apply(M(MessageTypes.Handback, new { delivered = "done earlier" }, "payments/DeveloperPriya", 53, 4));
        Assert.Equal(("handback", Lanes.NeedsYou, true), State(store, card.Id));
    }

    [Fact]
    public void ThePersonsMoveToDone_SurvivesALaterRunEnd_AndALaterHandBack()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 54);
        p.Apply(Claim("DeveloperPriya", card.Id, 54, 0));
        p.Apply(M(MessageTypes.NeedsDecision, new { question = "which port?" }, "payments/DeveloperPriya", 54, 1));
        Move(store, card.Id, Lanes.Done, "you", 2);

        // The open question is louder than a run's end: without the placement the card would go back to Needs You.
        p.Apply(M(MessageTypes.Completed, new { reason = "ok" }, "payments/DeveloperPriya", 54, 3));
        Assert.Equal(("needs-decision", Lanes.Done, true), State(store, card.Id));
        p.Apply(M(MessageTypes.Handback, new { delivered = "anyway" }, "payments/DeveloperPriya", 54, 4));
        Assert.Equal(Lanes.Done, store.Card(card.Id)!.Lane);
        Assert.True(store.Card(card.Id)!.Placed);
    }

    [Fact]
    public void NewWorkOnACardPlacedInDone_TakesItOutOfDone_AndItsHandBackPutsItBack()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 55);
        p.Apply(Claim("DeveloperPriya", card.Id, 55, 0));
        Move(store, card.Id, Lanes.Done, "Manager", 1);

        p.Apply(Claim("DeveloperPriya", card.Id, 55, 2));
        Assert.Equal(("queued", Lanes.Todo, false), State(store, card.Id));
        p.Apply(M(MessageTypes.Progress, new { status = "again" }, "payments/DeveloperPriya", 55, 3));
        Assert.Equal(Lanes.InProgress, store.Card(card.Id)!.Lane);
        p.Apply(M(MessageTypes.Handback, new { delivered = "fixed again" }, "payments/DeveloperPriya", 55, 4));
        Assert.Equal(("handback", Lanes.Done), (store.Card(card.Id)!.Status, store.Card(card.Id)!.Lane));
    }

    [Theory]
    [InlineData(MessageTypes.Completed)]
    [InlineData(MessageTypes.Handback)]
    public void ADeliverableDeclaredComplete_PutsAPlacedInProgressCardWithAFinishedStatusInDone(string end)
    {
        var (db, store, p) = Board();
        using var _ = db;
        var card = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 56);
        p.Apply(Claim("DeveloperPriya", card.Id, 56, 0));
        p.Apply(M(end, new { reason = "ok", delivered = "fixed" }, "payments/DeveloperPriya", 56, 1));
        Move(store, card.Id, Lanes.InProgress, "Manager", 2);
        Assert.Equal(Lanes.InProgress, store.Card(card.Id)!.Lane);

        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, "payments/Manager", 56, 3));

        Assert.Equal(Lanes.Done, store.Card(card.Id)!.Lane);
        Assert.Empty(LeftOutCards.Entries(store));
    }
}
