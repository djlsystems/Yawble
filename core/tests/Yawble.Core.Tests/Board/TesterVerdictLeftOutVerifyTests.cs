using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// Checks beside the developers' own: a completed deliverable never raises a card that failed or that the person placed in
/// Needs You; a tester's PASS hand-back whose body has a test-count line starting with FAIL/FAILED and a number is still a
/// PASS on the tester's own card; a verdict naming a card the tester was told in another deliverable stays on the told
/// card. Hand-made messages and a temp board database only.
/// </summary>
public class TesterVerdictLeftOutVerifyTests
{
    private long _seq = 500;

    private Message M(string type, object payload, string source, long deliverable) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), source, deliverable, null, 0, DateTimeOffset.UtcNow);

    private Message Claim(string member, long card, long deliverable) =>
        new(++_seq, "agent.instruction.payments/" + member, new JsonObject { ["text"] = "work card " + card, ["card"] = card }.ToJsonString(),
            "payments/Manager", deliverable, null, 0, DateTimeOffset.UtcNow);

    private static (TempDb Db, BoardStore Store, BoardProjector P) Board()
    {
        var db = new TempDb();
        var store = new BoardStore(db.ConnectionString);
        var testers = new HashSet<string>(["TesterWren"], StringComparer.OrdinalIgnoreCase);
        return (db, store, new BoardProjector(store) { TestersOf = team => team == "payments" ? testers : new HashSet<string>() });
    }

    private static IReadOnlyList<TrailRow> Raises(BoardStore store, long card) =>
        [.. store.Trail(card).Where(t => t.Kind == LeftOutCards.TrailKind)];

    [Fact]
    public void AFailedMembersCard_IsNotRaisedOnCompletion()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var fix = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 40);
        p.Apply(Claim("DeveloperPriya", fix.Id, 40));
        p.Apply(M(MessageTypes.Failed, new { reason = "the model crashed", failureClass = FailureClasses.Failed }, "payments/DeveloperPriya", 40));

        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, "payments/Manager", 40));

        Assert.Empty(Raises(store, fix.Id));
        Assert.Empty(LeftOutCards.Entries(store));
        Assert.Equal(0, p.LeftOutRaised);
    }

    [Fact]
    public void ACardThePersonPlacedInNeedsYou_IsNotRaisedOnCompletion()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var verify = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 41);
        p.Apply(Claim("TesterWren", verify.Id, 41));
        store.Save(store.Card(verify.Id)! with { Lane = Lanes.NeedsYou, Placed = true });

        p.Apply(M(MessageTypes.DeliverableCompleted, new { delivered = "done" }, "payments/Manager", 41));

        Assert.Empty(Raises(store, verify.Id));
        Assert.Empty(LeftOutCards.Entries(store));
    }

    [Theory]
    [InlineData("- Failed: 0, Passed: 42")]
    [InlineData("FAILED: 0 of 14 classes")]
    [InlineData("- FAIL 4 ScriptDebugNodeTests (known sandbox-only, EACCES)")]
    public void APassHandBack_WithATestCountLineStartingWithFail_IsStillAPassOnTheOwnCard(string countLine)
    {
        var cards = new HashSet<long> { 1858, 1862 };
        var told = new HashSet<long> { 1862 };
        var verdicts = TesterVerdicts.OfHandback($"PASS 1862: card 1858 verified.\n{countLine}", 1862, told, cards);

        var v = Assert.Single(verdicts);
        Assert.Equal((1862L, TesterVerdicts.Pass), (v.Card, v.Verdict));
    }

    [Fact]
    public void AVerdictNamingACardToldInAnotherDeliverable_StaysOnTheToldCard()
    {
        // Card 77 was told to the tester, but it is not one of this deliverable's cards.
        var verdicts = TesterVerdicts.OfHandback("FAIL 77: the list is empty", 10, new HashSet<long> { 10, 77 }, new HashSet<long> { 10, 11 });

        Assert.Equal([new NamedVerdict(10, TesterVerdicts.Fail, "FAIL 77: the list is empty")], verdicts);
    }
}
