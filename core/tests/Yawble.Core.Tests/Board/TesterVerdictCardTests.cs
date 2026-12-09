using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;
using static Yawble.Core.Tests.Board.TimelineCalculatorTests;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A tester's verdict stays on the card the tester was told: a verdict line naming the card under test still moves the
/// tester's own card (on the board and in the completion check) and leaves the developer's card alone; a wake-up run
/// that ends without a hand-back keeps an earlier PASS. Fakes only: hand-made messages, a temp board database and a
/// fake clock.
/// </summary>
public class TesterVerdictCardTests
{
    private const string Team = "web";
    private static readonly IReadOnlySet<string> Testers = new HashSet<string>(["TesterKofi"], StringComparer.OrdinalIgnoreCase);

    private long _seq = 9000;

    private sealed class Deliverable(TempDb db, BoardStore store, BoardProjector p, long id) : IDisposable
    {
        public readonly BoardStore Store = store;
        public readonly long Id = id;
        public readonly List<Message> Thread = [];

        public void Apply(Message m)
        {
            Thread.Add(m);
            p.Apply(m);
        }

        public IReadOnlySet<long> Cards => TesterVerdicts.CardsOf(Store.CardsOfDeliverable(Id).Select(c => c.Id), Thread);

        public IReadOnlyList<RecordedVerdict> Recorded() => TesterVerdicts.Recorded(Thread, Team, Testers, Cards);

        public long[] CompletionFails() => TesterVerdicts.Outstanding(Thread, Team, Testers, Cards).Select(f => f.Card).ToArray();

        public IReadOnlyList<TrailRow> Trail(long card) => Store.Trail(card);

        public CardRow Card(long card) => Store.Card(card)!;

        public string? Untested(long card) => TesterRule.UntestedTester(Card(card), Trail(card), Testers);

        public void Dispose() => db.Dispose();
    }

    private Deliverable Open(long id)
    {
        var db = new TempDb();
        var store = new BoardStore(db.ConnectionString, new ManualClock(At("09:00")));
        var p = new BoardProjector(store) { TestersOf = t => t == Team ? Testers : new HashSet<string>() };
        var d = new Deliverable(db, store, p, id);
        p.ThreadOf = w => w == id ? d.Thread : null;
        return d;
    }

    private long Plan(Deliverable d, string title)
    {
        var c = d.Store.AddCard(Team, null, null, title, "spec", "queued", Lanes.Todo, d.Id, TimelineCalculator.Iso(At("09:00")));
        d.Store.AddTrail(c.Id, "Manager", "planned", title, TimelineCalculator.Iso(At("09:00")));
        return c.Id;
    }

    private Message Tell(string member, string text, long deliverable, DateTimeOffset at, long card) =>
        new(++_seq, MessageTypes.InstructionPrefix + Team + "/" + member, new JsonObject { ["text"] = text, ["card"] = card }.ToJsonString(),
            Team + "/Manager", deliverable, null, 0, at);

    private Message Wake(string member, long deliverable, DateTimeOffset at) =>
        new(++_seq, MessageTypes.InstructionPrefix + Team + "/" + member,
            new JsonObject { ["text"] = "Wake-up you asked for earlier (wake_me): check the build again" }.ToJsonString(),
            BusEngine.WakeSource, deliverable, null, 0, at);

    private Message Handback(string delivered, long deliverable, DateTimeOffset at, string member = "TesterKofi") =>
        new(++_seq, MessageTypes.Handback, JsonSerializer.Serialize(new { delivered }), Team + "/" + member, deliverable, null, 0, at);

    private Message RunEnded(long deliverable, DateTimeOffset at, bool handedBack, string member = "TesterKofi") =>
        new(++_seq, MessageTypes.Completed, JsonSerializer.Serialize(new { reason = "ok", handedBack }), Team + "/" + member, deliverable, null, 0, at);

    /// <summary>A developer's card built and handed back, and the tester told its verify card.</summary>
    private (long Dev, long Verify) Built(Deliverable d)
    {
        var dev = Plan(d, "Fix the Save button");
        var verify = Plan(d, "Verify the Save button");
        d.Apply(Tell("DeveloperAda", "fix it", d.Id, At("10:00"), dev));
        d.Apply(Handback("done: fixed", d.Id, At("10:20"), "DeveloperAda"));
        d.Apply(RunEnded(d.Id, At("10:21"), true, "DeveloperAda"));
        d.Apply(Tell("TesterKofi", "verify it", d.Id, At("10:30"), verify));
        return (dev, verify);
    }

    private static void AssertNoVerdictLines(Deliverable d, long card) =>
        Assert.DoesNotContain(d.Trail(card), t => t.Kind == TesterRule.VerdictKind || TesterRule.IsNoVerdictNote(t));

    [Fact]
    public void APassLeadingWithTheOwnCard_ThatNamesTheCardUnderTest_IsDoneOnTheOwnCard_TheDevelopersCardUntouched()
    {
        using var d = Open(101);
        var (dev, verify) = Built(d);
        var devTrail = d.Trail(dev).Count;
        var devCard = d.Card(dev);

        d.Apply(Handback($"PASS {verify}: card {dev} the Save button stores the row", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01"), true));

        Assert.Equal(Lanes.Done, d.Card(verify).Lane);
        Assert.Null(d.Untested(verify));
        AssertNoVerdictLines(d, verify);
        Assert.Equal(devTrail, d.Trail(dev).Count);
        Assert.Equal((devCard.Status, devCard.Lane), (d.Card(dev).Status, d.Card(dev).Lane));
        var v = Assert.Single(d.Recorded());
        Assert.Equal((verify, TesterVerdicts.Pass, verify), (v.Card, v.Verdict, v.ToldCard));
        Assert.Empty(d.CompletionFails());
    }

    [Fact]
    public void APassNamingOnlyTheCardUnderTest_IsStillTheTestersOwnCardsPass()
    {
        using var d = Open(102);
        var (dev, verify) = Built(d);
        var devTrail = d.Trail(dev).Count;

        d.Apply(Handback($"PASS {dev}: the Save button stores the row", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01"), true));

        Assert.Equal(Lanes.Done, d.Card(verify).Lane);
        Assert.Null(d.Untested(verify));
        AssertNoVerdictLines(d, verify);
        Assert.Equal(devTrail, d.Trail(dev).Count);
        Assert.Equal((verify, TesterVerdicts.Pass), (d.Recorded().Single().Card, d.Recorded().Single().Verdict));

        // The "card N" form naming only the card under test lands on the own card too.
        d.Apply(Tell("TesterKofi", "verify it again", d.Id, At("11:30"), verify));
        d.Apply(Handback($"PASS: card {dev} verified", d.Id, At("12:00")));
        Assert.Equal(devTrail, d.Trail(dev).Count);
        Assert.Equal(verify, d.Recorded().Last().Card);
        Assert.Null(d.Untested(verify));
    }

    [Fact]
    public void AFailNamingTheCardUnderTest_IsTheTestersOwnCardsFail_AndOutweighsAPassInTheSameHandBack()
    {
        using var d = Open(103);
        var (dev, verify) = Built(d);
        var devTrail = d.Trail(dev).Count;

        d.Apply(Handback($"PASS: card {verify} the steps ran\nFAIL: card {dev} the Save button does nothing", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01"), true));

        Assert.Equal([verify], d.CompletionFails());
        var v = Assert.Single(d.Recorded());
        Assert.Equal((verify, TesterVerdicts.Fail, $"FAIL: card {dev} the Save button does nothing"), (v.Card, v.Verdict, v.Line));
        Assert.Equal(devTrail, d.Trail(dev).Count);
        Assert.Null(d.Untested(verify)); // tested: its FAIL is on it
        AssertNoVerdictLines(d, verify);

        // Order does not matter: the FAIL still wins.
        Assert.Equal([new NamedVerdict(verify, TesterVerdicts.Fail, $"FAIL {dev}: broken")],
            TesterVerdicts.OfHandback($"FAIL {dev}: broken\nPASS: card {verify} ran", verify, new HashSet<long> { verify }, d.Cards));

        // A later PASS on the own card clears it.
        d.Apply(Tell("TesterKofi", "verify again", d.Id, At("12:00"), verify));
        d.Apply(Handback($"PASS {verify}: card {dev} fixed", d.Id, At("12:30")));
        Assert.Empty(d.CompletionFails());
    }

    [Fact]
    public void AWakeUpRunEndingWithoutAHandBack_AfterAPass_KeepsTheVerdictAndTheCardDone()
    {
        using var d = Open(104);
        var (dev, verify) = Built(d);
        d.Apply(Handback($"PASS {verify}: card {dev} verified", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01"), true));
        Assert.Equal(Lanes.Done, d.Card(verify).Lane);

        d.Apply(Wake("TesterKofi", d.Id, At("11:30")));
        d.Apply(RunEnded(d.Id, At("11:35"), false));

        Assert.Null(d.Untested(verify));
        Assert.Equal(Lanes.Done, d.Card(verify).Lane);
        Assert.DoesNotContain(d.Trail(verify), t => t.Text.StartsWith("Not Done yet", StringComparison.Ordinal));
        Assert.Equal((verify, TesterVerdicts.Pass), (d.Recorded().Single().Card, d.Recorded().Single().Verdict));
        Assert.Empty(d.CompletionFails());
    }

    [Fact]
    public void ARealNewAssignmentAfterThePass_StillResetsTheTestedState()
    {
        using var d = Open(105);
        var (dev, verify) = Built(d);
        d.Apply(Handback($"PASS {verify}: card {dev} verified", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01"), true));
        Assert.Null(d.Untested(verify));

        d.Apply(Tell("TesterKofi", "verify it again after the fix", d.Id, At("12:00"), verify));
        Assert.Equal("TesterKofi", d.Untested(verify));
        d.Apply(RunEnded(d.Id, At("12:30"), false));

        Assert.Equal("TesterKofi", d.Untested(verify));
        Assert.NotEqual(Lanes.Done, d.Card(verify).Lane);
    }

    [Fact]
    public void ATesterToldTwoCards_ThatNamesEach_GivesEachItsOwnVerdict_AndTheCardUnderTestNothing()
    {
        using var d = Open(106);
        var dev = Plan(d, "Fix the list");
        var first = Plan(d, "Verify the list");
        var second = Plan(d, "Verify the menu");
        d.Apply(Tell("DeveloperAda", "fix it", d.Id, At("10:00"), dev));
        d.Apply(Tell("TesterKofi", "verify the list", d.Id, At("10:30"), first));
        d.Apply(Tell("TesterKofi", "verify the menu", d.Id, At("10:31"), second));
        var devTrail = d.Trail(dev).Count;

        d.Apply(Handback($"FAIL {first}: card {dev} the list is empty\nPASS {second}: the menu opens", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01"), true));

        Assert.Equal([first], d.CompletionFails());
        Assert.Equal(TesterVerdicts.Pass, d.Recorded().Single(v => v.Card == second).Verdict);
        Assert.Single(d.Trail(first), t => t.Kind == TesterRule.VerdictKind && t.Text.StartsWith($"FAIL from TesterKofi's hand-back on card {second}: ", StringComparison.Ordinal));
        Assert.Null(d.Untested(first));
        Assert.Null(d.Untested(second));
        Assert.Equal(devTrail, d.Trail(dev).Count);
    }

    [Theory]
    [InlineData("- Failed: 0, Passed: 42")]
    [InlineData("FAILED: 0 of 14 classes")]
    [InlineData("- FAIL 4 ScriptDebugNodeTests (known sandbox-only, EACCES)")]
    [InlineData("- Failed 0, Passed 42")]
    [InlineData("FAIL 0")]
    public void ATestCountLineInAPassHandBack_IsNoVerdict_AndThePassStaysOnTheOwnCard(string countLine)
    {
        var cards = new HashSet<long> { 1858, 1862 };
        var verdicts = TesterVerdicts.OfHandback($"PASS 1862: card 1858 verified.\n{countLine}", 1862, new HashSet<long> { 1862 }, cards);

        Assert.Equal([new NamedVerdict(1862, TesterVerdicts.Pass, "PASS 1862: card 1858 verified.")], verdicts);
    }

    [Theory]
    [InlineData("Failed: 0, Passed: 42")]
    [InlineData("FAILED: 0 of 14 classes")]
    [InlineData("FAIL 4 ScriptDebugNodeTests (known sandbox-only, EACCES)")]
    public void ACountLineOpeningTheHandBack_KeepsItsOpeningVerdictOnTheToldCard(string opening)
    {
        // No card number: the opening verdict goes to the told card, as before.
        var verdicts = TesterVerdicts.OfHandback(opening + "\ndetails", 1862, new HashSet<long> { 1862 }, new HashSet<long> { 1862 });

        Assert.Equal([new NamedVerdict(1862, TesterVerdicts.Fail, opening)], verdicts);
    }

    [Fact]
    public void ALaterLineLedByAToldCard_OrNamingACard_StillCounts()
    {
        var cards = new HashSet<long> { 20, 21, 22 };
        var told = new HashSet<long> { 21, 22 };

        // A later line led by a told card.
        Assert.Equal([new NamedVerdict(21, TesterVerdicts.Pass, "PASS 21: ok"), new NamedVerdict(22, TesterVerdicts.Fail, "- FAIL 22: broken")],
            TesterVerdicts.OfHandback("PASS 21: ok\n- FAIL 22: broken", 22, told, cards));
        // A later line naming "card N" of the card under test goes to the told card, and the FAIL wins.
        Assert.Equal([new NamedVerdict(22, TesterVerdicts.Fail, "- FAIL: card 20 broken")],
            TesterVerdicts.OfHandback("PASS 22: steps ran\n- FAIL: card 20 broken", 22, told, cards));
        // A list after the verdict word: the first told card it names.
        Assert.Equal([new NamedVerdict(21, TesterVerdicts.Pass, "PASS 20, 21: verified")],
            TesterVerdicts.OfHandback("PASS 20, 21: verified", 22, told, cards));
    }
}
