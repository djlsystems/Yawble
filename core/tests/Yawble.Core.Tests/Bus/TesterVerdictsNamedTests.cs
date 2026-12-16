using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// TesterVerdicts.Named reads each "PASS/FAIL: card N" line of a hand-back, and Outstanding records each named verdict
/// about a card the tester was told on that card; a line naming only another card (the card under test) is the told
/// card's. A hand-back that names no card keeps its opening verdict on the told card. Built messages and a fake runner only.
/// </summary>
public class TesterVerdictsNamedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Team = "Alpha";
    private static readonly IReadOnlySet<string> Testers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TesterGary" };

    private static long _seq;

    private static Message Tell(string to, long card) =>
        new(++_seq, MessageTypes.InstructionPrefix + Team + "/" + to,
            $$"""{"instruction":"verify card {{card}}","card":{{card}}}""", Team + "/Manager", 1, 1, 1, DateTimeOffset.UnixEpoch);

    private static Message Handback(string delivered, string from = "TesterGary") =>
        new(++_seq, MessageTypes.Handback, System.Text.Json.JsonSerializer.Serialize(new { delivered }), Team + "/" + from, 1, 1, 1, DateTimeOffset.UnixEpoch);

    private static IReadOnlyList<OutstandingFail> Outstanding(params Message[] thread) =>
        TesterVerdicts.Outstanding(thread, Team, Testers, new HashSet<long> { 10, 11 });

    [Fact]
    public void Named_ReadsEachVerdictLine_TheFirstCardOnTheLine_InOrder()
    {
        var named = TesterVerdicts.Named(
            "Checked both cards.\r\n" +
            "**FAIL**: card 900001 the list is empty (item 1 / verify card 900002)\n" +
            "- PASS: card 7 a bullet is stripped before the verdict\n" +
            "  passed card #11 all good  \n" +
            "PASS with no card named\n" +
            "Failing card 12 is not a verdict word\n" +
            "FAILED: scorecard 5 and card 6");

        Assert.Equal(
            new[]
            {
                new NamedVerdict(900001, TesterVerdicts.Fail, "**FAIL**: card 900001 the list is empty (item 1 / verify card 900002)"),
                new NamedVerdict(7, TesterVerdicts.Pass, "- PASS: card 7 a bullet is stripped before the verdict"),
                new NamedVerdict(11, TesterVerdicts.Pass, "passed card #11 all good"),
                new NamedVerdict(6, TesterVerdicts.Fail, "FAILED: scorecard 5 and card 6"),
            },
            named);
        Assert.Empty(TesterVerdicts.Named(null));
        Assert.Equal(TesterVerdicts.MaxFailLine, TesterVerdicts.Named("FAIL: card 3 " + new string('x', 400)).Single().Line.Length);
    }

    [Fact]
    public void Named_StripsOneBulletOrNumber_ButOfAndTheFirstLineVerdictDoNot()
    {
        var named = TesterVerdicts.Named(
            "1. FAIL: card 12 the list is empty\n" +
            "  2) PASS: card 13 fine\n" +
            "* **FAIL** card 14 bold after a bullet\n" +
            "+ PASS: card 15 plus bullet\n" +
            "- - FAIL: card 16 only one marker is stripped\n" +
            "1.FAIL: card 17 no space after the number\n" +
            "-FAIL: card 18 no space after the dash");

        Assert.Equal(
            new[]
            {
                new NamedVerdict(12, TesterVerdicts.Fail, "1. FAIL: card 12 the list is empty"),
                new NamedVerdict(13, TesterVerdicts.Pass, "2) PASS: card 13 fine"),
                new NamedVerdict(14, TesterVerdicts.Fail, "* **FAIL** card 14 bold after a bullet"),
                new NamedVerdict(15, TesterVerdicts.Pass, "+ PASS: card 15 plus bullet"),
            },
            named);
        Assert.Null(TesterVerdicts.Of("- FAIL: card 12 broken"));
        Assert.Null(TesterVerdicts.Of("1. FAIL: card 12 broken"));
    }

    [Fact]
    public void ATesterToldBothCards_OneHandBackWithAFailAndAPass_RecordsEachOnItsCard()
    {
        var fails = Outstanding(Tell("TesterGary", 11), Tell("TesterGary", 10),
            Handback("PASS: card 10 fine\nFAIL: card 11 the Save button does nothing"));

        var fail = Assert.Single(fails);
        Assert.Equal(11, fail.Card);
        Assert.Equal("FAIL: card 11 the Save button does nothing", fail.FailLine);
        Assert.Equal(10, fail.ToldCard);
        Assert.Equal(_seq, fail.FailSeq);
        Assert.Contains("from TesterGary's hand-back on card 10", TesterVerdicts.Refusal(fails).Message);
    }

    [Fact]
    public void AFailNamingTheCardUnderTest_AndAPassOnTheToldCard_IsAFailOnTheToldCard()
    {
        var fails = Outstanding(Tell("TesterGary", 10), Handback("PASS: card 10 fine\nFAIL: card 11 the Save button does nothing"));

        var fail = Assert.Single(fails);
        Assert.Equal((10L, "FAIL: card 11 the Save button does nothing", (long?)10), (fail.Card, fail.FailLine, fail.ToldCard));
    }

    [Fact]
    public void AFailNamingTheCardUnderTest_IsPutOnTheToldCard()
    {
        var fails = Outstanding(Tell("TesterGary", 11), Handback("FAIL: card 10 the list is empty"));

        Assert.Equal(new long[] { 11 }, fails.Select(f => f.Card));
        Assert.DoesNotContain("hand-back on card", TesterVerdicts.Refusal(fails).Message);
    }

    [Fact]
    public void ALaterPassOnTheNamedCard_ClearsItsFail()
    {
        Assert.Empty(Outstanding(
            Tell("TesterGary", 11), Handback("FAIL: card 10 the list is empty"),
            Tell("TesterGary", 11), Handback("PASS: card 10 the list fills now")));
    }

    [Fact]
    public void AFailNamingACardOutsideTheDeliverable_StaysOnTheToldCard()
    {
        var fails = Outstanding(Tell("TesterGary", 10), Handback("FAIL: card 9999 broken"));

        var fail = Assert.Single(fails);
        Assert.Equal(10, fail.Card);
        Assert.Equal("FAIL: card 9999 broken", fail.FailLine);
        Assert.DoesNotContain("hand-back on card", TesterVerdicts.Refusal(fails).Message); // same card: no "from" clause
    }

    [Fact]
    public void APlainFail_StaysOnTheToldCard()
    {
        var fails = Outstanding(Tell("TesterGary", 10), Handback("FAIL\n\nthe Save button does nothing"));

        Assert.Equal(new long[] { 10 },fails.Select(f => f.Card));
        Assert.Equal("FAIL", fails[0].FailLine);
    }

    [Fact]
    public void ATesterWithNoToldCard_RecordsNothing_EvenANamedFail()
    {
        Assert.Empty(Outstanding(Handback("FAIL: card 10 broken")));
    }

    [Fact]
    public void AHandBackNamingOnlyAnotherToldCard_GivesTheToldCardNothing()
    {
        // The told card's earlier FAIL stands; the new hand-back is about card 11 only, which the tester was told too.
        var fails = Outstanding(
            Tell("TesterGary", 11), Tell("TesterGary", 10), Handback("FAIL: card 10 broken"),
            Tell("TesterGary", 10), Handback("PASS: card 11 fine"));

        Assert.Equal(new long[] { 10 }, fails.Select(f => f.Card));
        Assert.Equal("FAIL: card 10 broken", fails[0].FailLine);
    }

    [Fact]
    public void APassNamingOnlyTheCardUnderTest_ClearsTheToldCardsFail()
    {
        Assert.Empty(Outstanding(
            Tell("TesterGary", 10), Handback("FAIL: card 10 broken"),
            Tell("TesterGary", 10), Handback("PASS: card 11 fine")));
        Assert.Empty(Outstanding(
            Tell("TesterGary", 10), Handback("FAIL 10: card 11 broken"),
            Tell("TesterGary", 10), Handback("PASS 11: fixed")));
    }

    [Fact]
    public async Task TheEngine_PutsAFailNamingTheCardUnderTestOnTheTestersOwnCard()
    {
        using var db = new TempDb();
        var runner = new ScriptedRunner();
        string? refusal = null;
        var declared = false;
        var tested = false;
        runner.On("Alpha/DevDana", async (run, ct) => { await run.HandbackAsync("done: card 62 built", ct); return RunResult.Ok; });
        runner.On("Alpha/TesterGary", async (run, ct) =>
        {
            Volatile.Write(ref tested, true); // before the hand-back that wakes the Manager
            await run.HandbackAsync("PASS: card 61 verified\nFAIL: card 62 the Save button does nothing", ct);
            return RunResult.Ok;
        });
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            if (run.Items.Any(i => i.Source == MessageTypes.PersonSource && i.CausationSeq is null))
                await run.TellAsync("DevDana", "build card 62", 62, ct);
            else if (run.Items.Any(i => i.Source == "Alpha/DevDana" && i.Type == MessageTypes.Handback))
                await run.TellAsync("TesterGary", "verify card 61", 61, ct);
            else if (Volatile.Read(ref tested) && refusal is null && !declared)
            {
                // A busy refusal (the tester's run still ending) is retried on the Manager's next run.
                try { await run.DeliverableCompleteAsync("cards 61 and 62 delivered", ct); Volatile.Write(ref declared, true); }
                catch (BusRefusal r) when (r.Code == "tester_fail") { Volatile.Write(ref refusal, r.Message); }
                catch (BusRefusal r) when (r.Code == "busy") { }
            }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), Retros = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "DevDana", ct: Ct);
        await engine.AddMemberAsync("Alpha", "TesterGary", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "ship cards 61 and 62", ct: Ct);

        await Wait.UntilAsync(() => Volatile.Read(ref refusal) is not null || Volatile.Read(ref declared), "the Manager's declaration try");

        Assert.False(declared);
        Assert.NotNull(refusal);
        Assert.Contains("card ALP-61's latest test is a FAIL: TesterGary handed back \"FAIL: card 62 the Save button does nothing\"", refusal);
        Assert.DoesNotContain("hand-back on card", refusal);
        Assert.DoesNotContain("card ALP-62's latest test", refusal);
    }
}
