using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;
using static Yawble.Core.Tests.Board.TimelineCalculatorTests;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A tester's hand-back that names verdicts for several cards: each verdict lands on the card it names, on the board
/// (BoardProjector), in the completion check (TesterVerdicts.Outstanding) and in the digest ("== tester verdicts =="),
/// and the three agree; a card's live and rebuilt timelines are equal. Fakes only: hand-made messages, a temp board
/// database and a fake clock; the engine case uses the scripted runner.
/// </summary>
public class MultiCardHandbackVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Team = "web";
    private static readonly IReadOnlySet<string> Testers = new HashSet<string>(["TesterKofi"], StringComparer.OrdinalIgnoreCase);

    private long _seq = 7000;

    private sealed class Deliverable(TempDb db, BoardStore store, BoardProjector p, long id) : IDisposable
    {
        public readonly TempDb Db = db;
        public readonly BoardStore Store = store;
        public readonly long Id = id;
        /// <summary>Each deliverable's messages, as the bus keeps them; the projector reads a tester's hand-back over them.</summary>
        public readonly Dictionary<long, List<Message>> Threads = new() { [id] = [] };
        public List<Message> Thread => Threads[Id];

        public void Apply(Message m)
        {
            if (!Threads.TryGetValue(m.CorrelationId, out var thread)) Threads[m.CorrelationId] = thread = [];
            thread.Add(m);
            p.Apply(m);
        }

        public IReadOnlySet<long> CardsOf(long deliverable) =>
            TesterVerdicts.CardsOf(Store.CardsOfDeliverable(deliverable).Select(c => c.Id), Threads.GetValueOrDefault(deliverable) ?? []);

        public IReadOnlySet<long> Cards => CardsOf(Id);

        public long[] CompletionFails() => TesterVerdicts.Outstanding(Thread, Team, Testers, Cards).Select(f => f.Card).ToArray();

        public IReadOnlyList<OutstandingFail> Outstanding() => TesterVerdicts.Outstanding(Thread, Team, Testers, Cards);

        public IReadOnlyList<RecordedVerdict> Recorded(long deliverable) =>
            TesterVerdicts.Recorded(Threads.GetValueOrDefault(deliverable) ?? [], Team, Testers, CardsOf(deliverable));

        public List<string> DigestVerdicts()
        {
            var input = new DigestInput(Id, Team, "running", Thread, [], [], [], Testers, At("13:00"), Cards: Cards);
            return DeliverableDigest.Build(input).Text.Split('\n')
                .SkipWhile(l => l != "== tester verdicts ==").Skip(1).TakeWhile(l => l.Length > 0).ToList();
        }

        public IReadOnlyList<TrailRow> Trail(long card) => Store.Trail(card);

        public CardRow Card(long card) => Store.Card(card)!;

        public string? Untested(long card) => TesterRule.UntestedTester(Card(card), Trail(card), Testers);

        public void Dispose() => Db.Dispose();
    }

    private Deliverable Open(long id)
    {
        var db = new TempDb();
        var store = new BoardStore(db.ConnectionString, new ManualClock(At("09:00")));
        var p = new BoardProjector(store) { TestersOf = t => t == Team ? Testers : new HashSet<string>() };
        var d = new Deliverable(db, store, p, id);
        p.ThreadOf = w => d.Threads.TryGetValue(w, out var t) ? t : null;
        return d;
    }

    private long Plan(Deliverable d, string title)
    {
        var c = d.Store.AddCard(Team, null, null, title, "spec", "queued", Lanes.Todo, d.Id, TimelineCalculator.Iso(At("09:00")));
        d.Store.AddTrail(c.Id, "Manager", "planned", title, TimelineCalculator.Iso(At("09:00")));
        return c.Id;
    }

    private Message M(string type, object payload, string member, long deliverable, DateTimeOffset at) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), Team + "/" + member, deliverable, null, 0, at);

    private Message Tell(string member, string text, long deliverable, DateTimeOffset at, long card) =>
        new(++_seq, MessageTypes.InstructionPrefix + Team + "/" + member, new JsonObject { ["text"] = text, ["card"] = card }.ToJsonString(),
            Team + "/Manager", deliverable, null, 0, at);

    private Message Handback(string delivered, long deliverable, DateTimeOffset at, string member = "TesterKofi") =>
        M(MessageTypes.Handback, new { delivered }, member, deliverable, at);

    private Message RunEnded(long deliverable, DateTimeOffset at, string member = "TesterKofi") =>
        M(MessageTypes.Completed, new { reason = "ok", handedBack = true }, member, deliverable, at);

    private static void AssertLiveEqualsRebuilt(Deliverable d, params long[] cards)
    {
        foreach (var id in cards)
        {
            var live = new BoardTimeline(d.Store).OfCard(d.Card(id), [], At("14:00"));
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(d.Db.ConnectionString))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "DELETE FROM board_timeline WHERE card_id = $c; UPDATE board_cards SET timeline_rebuild = 1, timeline_rebuilt = 0, started_at = NULL WHERE id = $c;";
                cmd.Parameters.AddWithValue("$c", id);
                cmd.ExecuteNonQuery();
            }
            var rebuilt = new BoardTimeline(d.Store).OfCard(d.Card(id), [], At("14:00"));
            Assert.True(rebuilt.Time.Rebuilt);
            Assert.Equal(live.Bands, rebuilt.Bands);
            Assert.Equal(live.Markers.Select(m => (m.Kind, m.At)), rebuilt.Markers.Select(m => (m.Kind, m.At)));
        }
    }

    // ---------------------------------------------------------------- Named: list markers

    [Fact]
    public void Named_CountsABulletAndANumberedVerdict_OfAndTheFirstLineAreUnchanged()
    {
        const string text = "Checked both.\n- FAIL: card 21 the list is empty\n1. PASS: card 22 the steps ran";

        Assert.Equal(
            [
                new NamedVerdict(21, TesterVerdicts.Fail, "- FAIL: card 21 the list is empty"),
                new NamedVerdict(22, TesterVerdicts.Pass, "1. PASS: card 22 the steps ran"),
            ],
            TesterVerdicts.Named(text));
        // Of reads only how the hand-back starts, with no list marker stripped, as before.
        Assert.Null(TesterVerdicts.Of(text));
        Assert.Null(TesterVerdicts.Of("- FAIL: card 21 the list is empty"));
        Assert.Null(TesterVerdicts.Of("1. PASS: card 22 the steps ran"));
        Assert.Null(TesterVerdicts.Of("2) PASS: card 22"));
        Assert.Equal(TesterVerdicts.Fail, TesterVerdicts.Of("FAIL: card 21"));
        Assert.Equal(TesterVerdicts.Pass, TesterVerdicts.Of("**PASS**: card 22"));
        Assert.Equal(TesterVerdicts.Fail, TesterVerdicts.Of("## FAILED"));
        Assert.Equal("- FAIL: card 21 the list is empty", TesterVerdicts.FirstLine("- FAIL: card 21 the list is empty\nmore"));

        var cards = new HashSet<long> { 21, 22 };
        // Card 21 was told to the tester too: the bulleted FAIL is on it.
        Assert.Equal([new NamedVerdict(21, TesterVerdicts.Fail, "- FAIL: card 21 broken")],
            TesterVerdicts.OfHandback("- FAIL: card 21 broken", 22, new HashSet<long> { 21, 22 }, cards));
        // Card 21 is the card under test, not told to the tester: the FAIL is the tester's own card's.
        Assert.Equal([new NamedVerdict(22, TesterVerdicts.Fail, "- FAIL: card 21 broken")],
            TesterVerdicts.OfHandback("- FAIL: card 21 broken", 22, new HashSet<long> { 22 }, cards));
        // A FAIL naming a card outside the deliverable, bulleted or plain, stays on the told card.
        Assert.Equal([new NamedVerdict(22, TesterVerdicts.Fail, "- FAIL: card 99 broken")],
            TesterVerdicts.OfHandback("- FAIL: card 99 broken", 22, new HashSet<long> { 22 }, cards));
        Assert.Equal([new NamedVerdict(22, TesterVerdicts.Fail, "FAIL: card 99 broken")],
            TesterVerdicts.OfHandback("FAIL: card 99 broken", 22, new HashSet<long> { 22 }, cards));
    }

    // ---------------------------------------------------------------- one hand-back, two cards

    [Fact]
    public void ToldTwoCards_FailForOneAndPassForTheRunsCard_BoardDigestAndCompletionAgree_ALaterPassClearsIt()
    {
        using var d = Open(80);
        var dev = Plan(d, "Verify the Save button");
        var verify = Plan(d, "Verify the steps");
        d.Apply(Tell("TesterKofi", "verify the Save button", d.Id, At("10:00"), dev));
        d.Apply(Tell("TesterKofi", "verify the steps", d.Id, At("10:30"), verify));
        d.Apply(Handback($"Checked both.\n- FAIL: card {dev} Save does nothing\n1. PASS: card {verify} the steps ran", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01")));

        var line = Assert.Single(d.Trail(dev), t => t.Kind == TesterRule.VerdictKind);
        Assert.Equal($"FAIL from TesterKofi's hand-back on card {verify}: - FAIL: card {dev} Save does nothing", line.Text);
        Assert.DoesNotContain(d.Trail(verify), t => t.Kind == TesterRule.VerdictKind || TesterRule.IsNoVerdictNote(t));
        Assert.Null(d.Untested(verify));
        Assert.Equal(Lanes.Done, d.Card(verify).Lane);
        Assert.Equal([dev], d.CompletionFails());
        Assert.Equal(verify, d.Outstanding().Single().ToldCard);
        Assert.Equal(
            [
                $"- card {dev}: FAIL, from TesterKofi's hand-back on card {verify}: «- FAIL: card {dev} Save does nothing»",
                $"- card {verify}: PASS, from TesterKofi's hand-back: «1. PASS: card {verify} the steps ran»",
            ],
            d.DigestVerdicts());

        // Fixed and verified again on the same verify card: the PASS for the other told card clears its FAIL.
        d.Apply(Tell("TesterKofi", "verify again", d.Id, At("11:40"), verify));
        d.Apply(Handback($"PASS: card {dev} Save stores the row\nPASS: card {verify} the steps ran", d.Id, At("12:00")));
        d.Apply(RunEnded(d.Id, At("12:01")));

        Assert.Empty(d.CompletionFails());
        Assert.Equal(2, d.Trail(dev).Count(t => t.Kind == TesterRule.VerdictKind));
        Assert.StartsWith($"PASS from TesterKofi's hand-back on card {verify}: ", d.Trail(dev).Last(t => t.Kind == TesterRule.VerdictKind).Text);
        Assert.Null(d.Untested(dev));
        Assert.Null(d.Untested(verify));
        Assert.Equal(4, d.DigestVerdicts().Count);
        AssertLiveEqualsRebuilt(d, dev, verify);
    }

    [Fact]
    public void AllVerdictsToOtherToldCards_TheRunsCardGetsTheNote_IsHeldOutOfDone_AndItsRunEndDoesNotTestIt()
    {
        using var d = Open(81);
        var dev = Plan(d, "Verify the list fix");
        var other = Plan(d, "Verify the menu fix");
        var verify = Plan(d, "Verify the list");
        d.Apply(Tell("TesterKofi", "verify the list fix", d.Id, At("10:00"), dev));
        d.Apply(Tell("TesterKofi", "verify the menu fix", d.Id, At("10:01"), other));
        d.Apply(Tell("TesterKofi", "verify the list", d.Id, At("10:30"), verify));
        d.Apply(Handback($"FAIL: card {dev} the list is empty\n* PASS: card {other} the menu opens", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01")));

        var trail = d.Trail(verify);
        var handed = trail.ToList().FindIndex(t => t.Kind == "handed back");
        Assert.True(TesterRule.IsNoVerdictNote(trail[handed + 1]));
        Assert.Equal($"{TesterRule.NoVerdictPrefix}TesterKofi's hand-back: it gives its verdict to card {dev}, card {other}.", trail[handed + 1].Text);
        Assert.Equal("TesterKofi", d.Untested(verify));
        Assert.NotEqual(Lanes.Done, d.Card(verify).Lane);
        Assert.Contains(trail, t => t.Kind == "comment" && t.Text.StartsWith("Not Done yet: TesterKofi", StringComparison.Ordinal));
        Assert.Contains(d.Trail(dev), t => t.Kind == TesterRule.VerdictKind && t.Text.StartsWith("FAIL from TesterKofi's hand-back on card " + verify, StringComparison.Ordinal));
        Assert.Contains(d.Trail(other), t => t.Kind == TesterRule.VerdictKind && t.Text.StartsWith("PASS from TesterKofi's hand-back on card " + verify, StringComparison.Ordinal));
        Assert.Equal([dev], d.CompletionFails());
        Assert.DoesNotContain(d.DigestVerdicts(), l => l.StartsWith($"- card {verify}:", StringComparison.Ordinal));
        AssertLiveEqualsRebuilt(d, dev, other, verify);
    }

    [Fact]
    public void AFailNamingAnUnknownCard_StaysOnTheRunsCard_OnTheBoardInTheDigestAndInTheCompletionCheck()
    {
        using var d = Open(82);
        var dev = Plan(d, "Fix it");
        var verify = Plan(d, "Verify it");
        d.Apply(Tell("DeveloperAda", "fix it", d.Id, At("10:00"), dev));
        d.Apply(Tell("TesterKofi", "verify it", d.Id, At("10:30"), verify));
        var devTrail = d.Trail(dev).Count;
        d.Apply(Handback("FAIL: card 987654 the list is empty", d.Id, At("11:00")));

        Assert.Equal(devTrail, d.Trail(dev).Count);
        Assert.DoesNotContain(d.Trail(verify), t => t.Kind == TesterRule.VerdictKind || TesterRule.IsNoVerdictNote(t));
        Assert.Null(d.Untested(verify));
        Assert.Equal([verify], d.CompletionFails());
        Assert.Equal([$"- card {verify}: FAIL, from TesterKofi's hand-back: «FAIL: card 987654 the list is empty»"], d.DigestVerdicts());
        Assert.DoesNotContain("hand-back on card", TesterVerdicts.Refusal(d.Outstanding()).Message);
    }

    [Fact]
    public void TheItemAndVerifyCardShape_TheFailLandsOnTheFirstNamedCardOnly()
    {
        using var d = Open(83);
        var told = Plan(d, "Verify the fix");          // X: the card the run was told
        var failing = Plan(d, "Verify the list fix");   // Y: the card the FAIL is about, told to the tester earlier
        var mentioned = Plan(d, "Verify the list");     // Z: named later on the same line, told to the tester too
        d.Apply(Tell("TesterKofi", "verify the list fix", d.Id, At("10:00"), failing));
        d.Apply(Tell("TesterKofi", "verify the list", d.Id, At("10:01"), mentioned));
        d.Apply(Tell("TesterKofi", "verify the fix", d.Id, At("10:30"), told));
        var zTrail = d.Trail(mentioned).Count;
        d.Apply(Handback($"FAIL: card {failing} the list is empty (item 1 / verify card {mentioned})", d.Id, At("11:00")));

        Assert.Single(d.Trail(failing), t => t.Kind == TesterRule.VerdictKind);
        Assert.Equal(zTrail, d.Trail(mentioned).Count);
        Assert.Contains(d.Trail(told), t => TesterRule.IsNoVerdictNote(t) && t.Text.EndsWith($"to card {failing}.", StringComparison.Ordinal));
        Assert.Equal([failing], d.CompletionFails());
        Assert.Equal(told, d.Outstanding().Single().ToldCard);
        var digest = Assert.Single(d.DigestVerdicts());
        Assert.StartsWith($"- card {failing}: FAIL, from TesterKofi's hand-back on card {told}: ", digest);
        Assert.Contains($"card {failing}'s latest test is a FAIL", TesterVerdicts.Refusal(d.Outstanding()).Message);
        Assert.Contains($"from TesterKofi's hand-back on card {told}", TesterVerdicts.Refusal(d.Outstanding()).Message);
    }

    // ---------------------------------------------------------------- the told card: board vs completion check

    private static int HandbackMarkers(Deliverable d, long card) => d.Store.Timeline(card).Count(l => l.Marker == TimeMarkers.Handback);

    /// <summary>
    /// The tester is told the newer card first and the older card second. The hand-back goes on the card told last (the
    /// older one), as the completion check reads it: its "handed back" line, its time marker, and no note on the newer card.
    /// </summary>
    [Fact]
    public void ToldTwoCardsInReverseIdOrder_TheBoardAndTheCompletionCheckPutTheVerdictOnTheSameCard()
    {
        using var d = Open(84);
        var older = Plan(d, "Verify the list");
        var newer = Plan(d, "Verify the menu");
        Assert.True(older < newer);
        d.Apply(Tell("TesterKofi", "verify the menu", d.Id, At("10:00"), newer));
        d.Apply(Handback("PASS\n\nthe menu opens", d.Id, At("10:20")));
        d.Apply(RunEnded(d.Id, At("10:21")));
        Assert.Null(d.Untested(newer));

        d.Apply(Tell("TesterKofi", "verify the list", d.Id, At("10:30"), older));
        d.Apply(Handback("FAIL\n\nthe list is empty", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01")));

        // The completion check: the FAIL is on the card told last (the older one).
        Assert.Equal([older], d.CompletionFails());
        Assert.Equal(older, d.Outstanding().Single().ToldCard);
        // The board: the hand-back is on that same card, which counts as tested; the newer card keeps its PASS only.
        var olderTrail = d.Trail(older);
        var handed = Assert.Single(olderTrail, t => t.Kind == "handed back");
        Assert.Equal(("TesterKofi", "FAIL\n\nthe list is empty"), (handed.Source, handed.Text));
        Assert.DoesNotContain(olderTrail, t => t.Kind == TesterRule.VerdictKind || TesterRule.IsNoVerdictNote(t));
        Assert.Null(d.Untested(older));
        Assert.Null(d.Untested(newer));
        Assert.Equal(Lanes.Done, d.Card(older).Lane);
        var newerTrail = d.Trail(newer);
        Assert.Single(newerTrail, t => t.Kind == "handed back");
        Assert.DoesNotContain(newerTrail, t => t.Kind == TesterRule.VerdictKind || TesterRule.IsNoVerdictNote(t));
        Assert.Equal((1, 1), (HandbackMarkers(d, newer), HandbackMarkers(d, older)));
        Assert.Equal([$"- card {newer}: PASS, from TesterKofi's hand-back: «PASS»", $"- card {older}: FAIL, from TesterKofi's hand-back: «FAIL»"],
            d.DigestVerdicts());

        // A named PASS for the older card later: both sides clear it, and it lands on the older card again.
        d.Apply(Tell("TesterKofi", "verify the list again", d.Id, At("11:30"), older));
        d.Apply(Handback($"PASS: card {older} the list fills", d.Id, At("12:00")));
        Assert.Empty(d.CompletionFails());
        Assert.Equal($"PASS: card {older} the list fills", d.Trail(older).Last(t => t.Kind == "handed back").Text);
        Assert.Single(d.Trail(newer), t => t.Kind == "handed back");
        Assert.Equal((1, 2), (HandbackMarkers(d, newer), HandbackMarkers(d, older)));
        AssertLiveEqualsRebuilt(d, older, newer);
    }

    /// <summary>
    /// A card told to the tester in one deliverable is claimed by another deliverable before the tester hands back in the
    /// first. The completion check of the first deliverable reads the hand-back on that card (told in its thread); the
    /// board puts it there too, with its marker, and the second deliverable records nothing from it.
    /// </summary>
    [Fact]
    public void ACardReClaimedByAnotherDeliverable_BeforeTheTestersHandBack_TheBoardAndTheCompletionCheckBothRecordIt()
    {
        using var d = Open(85);
        const long later = 86;
        var verify = Plan(d, "Verify the export");
        var other = Plan(d, "Verify the import");
        d.Apply(Tell("TesterKofi", "verify the export", d.Id, At("10:00"), verify));
        d.Apply(Tell("DeveloperAda", "fix the export", later, At("10:30"), verify));
        Assert.Equal(later, d.Card(verify).Deliverable);
        Assert.DoesNotContain(verify, d.Store.CardsOfDeliverable(d.Id).Select(c => c.Id));

        d.Apply(Handback("FAIL\n\nthe export is empty", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01")));

        var recorded = Assert.Single(d.Recorded(d.Id));
        Assert.Equal((verify, TesterVerdicts.Fail, verify), (recorded.Card, recorded.Verdict, recorded.ToldCard));
        Assert.Equal([verify], d.CompletionFails());
        Assert.Empty(d.Recorded(later));
        var handed = Assert.Single(d.Trail(verify), t => t.Kind == "handed back");
        Assert.Equal(("TesterKofi", "FAIL\n\nthe export is empty"), (handed.Source, handed.Text));
        Assert.DoesNotContain(d.Trail(verify), TesterRule.IsNoVerdictNote);
        Assert.Null(d.Untested(verify));
        Assert.Equal(1, HandbackMarkers(d, verify));
        Assert.DoesNotContain(d.Store.LooseTimeline(d.Id), l => l.Marker == TimeMarkers.Handback);
        Assert.DoesNotContain(d.Trail(other), t => t.Kind is "handed back" or TesterRule.VerdictKind);

        // A later named PASS for it in the first deliverable, the card still claimed by the second: it is one of the first
        // deliverable's cards on both sides (told in its thread), so the PASS clears the FAIL there and lands on the card.
        d.Apply(Handback($"- PASS: card {verify} the export has rows", d.Id, At("12:30")));
        Assert.Equal(later, d.Card(verify).Deliverable);
        Assert.Contains(verify, d.Cards);
        Assert.Empty(d.CompletionFails());
        Assert.Equal(TesterVerdicts.Pass, d.Recorded(d.Id).Last().Verdict);
        Assert.Equal(2, d.Trail(verify).Count(t => t.Kind == "handed back"));
        Assert.DoesNotContain(d.Trail(verify), TesterRule.IsNoVerdictNote);
        Assert.Null(d.Untested(verify));
        AssertLiveEqualsRebuilt(d, verify);
    }

    /// <summary>
    /// A hand-back whose only verdict line names a card outside the deliverable ("- FAIL: card 99999"): it is the tester's
    /// verdict on its own card, on the board and in the completion check, and the run's card counts as tested.
    /// </summary>
    [Fact]
    public void AVerdictLineNamingOnlyACardOutsideTheDeliverable_IsTheRunsCardsVerdict_OnTheBoardAndInTheCompletionCheck()
    {
        using var d = Open(87);
        var dev = Plan(d, "Fix it");
        var verify = Plan(d, "Verify it");
        d.Apply(Tell("DeveloperAda", "fix it", d.Id, At("10:00"), dev));
        d.Apply(Tell("TesterKofi", "verify it", d.Id, At("10:30"), verify));
        var devTrail = d.Trail(dev).Count;
        d.Apply(Handback("Checked.\n- FAIL: card 99999 the list is empty", d.Id, At("11:00")));
        d.Apply(RunEnded(d.Id, At("11:01")));

        var recorded = Assert.Single(d.Recorded(d.Id));
        Assert.Equal((verify, TesterVerdicts.Fail, "- FAIL: card 99999 the list is empty"), (recorded.Card, recorded.Verdict, recorded.Line));
        Assert.Equal([verify], d.CompletionFails());
        Assert.Equal([$"- card {verify}: FAIL, from TesterKofi's hand-back: «- FAIL: card 99999 the list is empty»"], d.DigestVerdicts());
        Assert.DoesNotContain(d.Trail(verify), t => t.Kind == TesterRule.VerdictKind || TesterRule.IsNoVerdictNote(t));
        Assert.Null(d.Untested(verify));
        Assert.Equal(devTrail, d.Trail(dev).Count);

        // A later PASS for the run's card clears it, on both sides.
        d.Apply(Tell("TesterKofi", "verify it again", d.Id, At("11:30"), verify));
        d.Apply(Handback("PASS\n\nthe list fills", d.Id, At("12:00")));
        Assert.Equal((verify, TesterVerdicts.Pass), (d.Recorded(d.Id).Last().Card, d.Recorded(d.Id).Last().Verdict));
        Assert.Empty(d.CompletionFails());
        Assert.Null(d.Untested(verify));
    }

    // ---------------------------------------------------------------- the engine: a later PASS lets the declaration through

    [Fact]
    public async Task TheEngine_AFailNamingTheCardUnderTest_ThenALaterNamedPass_DeclaresWithoutACloseOverFail()
    {
        using var db = new TempDb();
        var runner = new ScriptedRunner();
        var testerRuns = 0;
        var handled = 0;
        var refusals = new List<string>();
        var declared = false;
        runner.On("Alpha/DevDana", async (run, ct) => { await run.HandbackAsync("done: card 72 built", ct); return RunResult.Ok; });
        runner.On("Alpha/TesterGary", async (run, ct) =>
        {
            var n = Interlocked.Increment(ref testerRuns);
            await run.HandbackAsync(n == 1
                ? "PASS: card 71 verified\n- FAIL: card 72 the Save button does nothing"
                : "1. PASS: card 72 Save stores the row\n2. PASS: card 71 verified", ct);
            return RunResult.Ok;
        });
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            if (run.Items.Any(i => i.Source == MessageTypes.PersonSource && i.CausationSeq is null))
            {
                await run.TellAsync("DevDana", "build card 72", 72, ct);
                return RunResult.Ok;
            }
            if (run.Items.Any(i => i.Source == "Alpha/DevDana" && i.Type == MessageTypes.Handback))
            {
                await run.TellAsync("TesterGary", "verify card 71", 71, ct);
                return RunResult.Ok;
            }
            var n = Volatile.Read(ref testerRuns);
            if (n <= handled || Volatile.Read(ref declared)) return RunResult.Ok;
            try
            {
                await run.DeliverableCompleteAsync("cards 71 and 72 delivered", ct);
                Volatile.Write(ref declared, true);
                handled = n;
            }
            catch (BusRefusal r) when (r.Code == "tester_fail")
            {
                lock (refusals) refusals.Add(r.Message);
                handled = n;
                await run.TellAsync("DevDana", "fix card 72: Save does nothing", 72, ct);
            }
            catch (BusRefusal r) when (r.Code == "busy") { }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), Retros = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "DevDana", ct: Ct);
        await engine.AddMemberAsync("Alpha", "TesterGary", ct: Ct);
        await engine.StartAsync(Ct);
        var root = (await engine.PersonTellAsync("Alpha", "Manager", "ship cards 71 and 72", ct: Ct)).Seq;

        await Wait.UntilAsync(() => Volatile.Read(ref declared), "the declaration after the later PASS");

        var refused = Assert.Single(refusals);
        // The FAIL names the developer's card 72, but it is the tester's verdict on its own card 71.
        Assert.Contains("card ALP-71's latest test is a FAIL: TesterGary handed back \"- FAIL: card 72 the Save button does nothing\"", refused);
        Assert.DoesNotContain("hand-back on card", refused);
        Assert.DoesNotContain("card 72's latest test", refused);
        Assert.Empty(await engine.OpenDecisionsAsync("Alpha", Ct));
        using var store = db.OpenStore();
        var completed = store.Deliverable(root).Single(m => m.Type == MessageTypes.DeliverableCompleted);
        Assert.Null(JsonNode.Parse(completed.Payload)![Yawble.Core.Board.ClosedOverFail.Field]);
    }
}
