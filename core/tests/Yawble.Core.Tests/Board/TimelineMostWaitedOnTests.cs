using System.Text.Json;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;
using C = Yawble.Core.Board.TimeCategories;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A deliverable's time split names the member its Waiting on a teammate time waited on most, with how long, and the
/// deliverable digest says it; both leave it out when nothing waited. Fixed times only.
/// </summary>
public class TimelineMostWaitedOnTests
{
    private static DateTimeOffset At(string hhmm) => TimelineCalculatorTests.At(hhmm);

    private static TimelineState S(string at, string category, string member, bool done = false) => new(At(at), category, done, member);

    private static CardTimeline Card(long id, string member, string created, params TimelineState[] states) =>
        TimelineCalculator.Card(new CardTimelineInput(id, member, $"card {id}", At(created), At(created), null, null, false, states, [], [], [], []), At("13:00"));

    private static DeliverableTimeline Deliverable(params CardTimeline[] cards) =>
        TimelineCalculator.Deliverable(new DeliverableTimelineInput(5, At("10:00"), [new DeliverableEnd(At("12:40"), "completed")], cards, []), At("13:00"));

    private static long Min(double m) => (long)TimeSpan.FromMinutes(m).TotalMilliseconds;

    [Fact]
    public void TheMemberWaitedOnMost_IsInTheTimeSplit_WithItsDuration()
    {
        // Ada's card waits 10 minutes after her hand-back; TesterYuki's card waits 2 h 10 m with no run of his queued.
        var w = Deliverable(
            Card(1, "DeveloperAda", "10:00", S("10:00", C.AgentWorking, "DeveloperAda"), S("10:20", C.WaitingOnTeammate, "DeveloperAda"), S("10:30", C.WasDone, "DeveloperAda", done: true)),
            Card(2, "TesterYuki", "10:30", S("10:30", C.WaitingForSlot, "TesterYuki"), S("12:40", C.WasDone, "TesterYuki", done: true)));

        Assert.Equal(Min(140), w.Time.Breakdown.Single(b => b.Category == C.WaitingOnTeammate).Ms);
        Assert.Equal(new WaitedOn("TesterYuki", Min(130)), w.Time.MostWaitedOn);
        Assert.Equal("Most waited on: TesterYuki (2 h 10 m)", w.Time.MostWaitedOn!.Text);
        var json = w.Time.ToJson();
        Assert.Equal("TesterYuki", json["mostWaitedOn"]!["member"]!.GetValue<string>());
        Assert.Equal(Min(130), json["mostWaitedOn"]!["ms"]!.GetValue<long>());
        Assert.Contains("; Most waited on: TesterYuki (2 h 10 m)", BoardTimeline.Describe(w.Time));
        // The breakdown still adds up; the wire's bands are unchanged (category, start, end).
        Assert.Equal(w.Time.OverallMs, w.Time.Breakdown.Sum(b => b.Ms));
        Assert.All(BoardTimeline.Json(w)["summary"]!.AsArray(), b => Assert.Equal(3, b!.AsObject().Count));
    }

    [Fact]
    public void NoWaiting_NoMostWaitedOn_OnTheWireOrInWords()
    {
        var w = Deliverable(Card(1, "DeveloperAda", "10:00", S("10:00", C.AgentWorking, "DeveloperAda"), S("12:40", C.WasDone, "DeveloperAda", done: true)));
        Assert.Null(w.Time.MostWaitedOn);
        Assert.False(w.Time.ToJson().ContainsKey("mostWaitedOn"));
        Assert.DoesNotContain("waited on", BoardTimeline.Describe(w.Time));
        // A card's own time never carries it.
        Assert.Null(Card(1, "DeveloperAda", "10:00", S("10:00", C.WaitingOnTeammate, "DeveloperAda")).Time.MostWaitedOn);
    }

    [Fact]
    public void WaitingUnderWork_DoesNotCount_AndTwoCardsOnOneMemberCountOnce()
    {
        // 10:00-11:00 Ada works card 1 while card 2 waits on TesterYuki: the deliverable is working, not waiting.
        // 11:00-11:30 cards 2 and 3 both wait on TesterYuki: 30 minutes, not 60. 11:30-12:40 card 4 waits on Bo: 70 minutes.
        var w = Deliverable(
            Card(1, "DeveloperAda", "10:00", S("10:00", C.AgentWorking, "DeveloperAda"), S("11:00", C.WasDone, "DeveloperAda", done: true)),
            Card(2, "TesterYuki", "10:00", S("10:00", C.WaitingOnTeammate, "TesterYuki"), S("11:30", C.WasDone, "TesterYuki", done: true)),
            Card(3, "TesterYuki", "11:00", S("11:00", C.WaitingOnTeammate, "TesterYuki"), S("11:30", C.WasDone, "TesterYuki", done: true)),
            Card(4, "DeveloperBo", "11:30", S("11:30", C.WaitingOnTeammate, "DeveloperBo"), S("12:40", C.WasDone, "DeveloperBo", done: true)));
        Assert.Equal(new WaitedOn("DeveloperBo", Min(70)), w.Time.MostWaitedOn);
    }

    [Fact]
    public void ATie_IsBrokenByName()
    {
        var w = Deliverable(
            Card(1, "TesterYuki", "10:00", S("10:00", C.WaitingOnTeammate, "TesterYuki"), S("11:00", C.WasDone, "TesterYuki", done: true)),
            Card(2, "TesterRobert", "11:00", S("11:00", C.WaitingOnTeammate, "TesterRobert"), S("12:00", C.WasDone, "TesterRobert", done: true)));
        Assert.Equal(new WaitedOn("TesterRobert", Min(60)), w.Time.MostWaitedOn);
    }

    [Theory]
    [InlineData(130, "2 h 10 m")]
    [InlineData(5.5, "5 m 30 s")]
    [InlineData(0.75, "45 s")]
    public void TheDuration_ReadsAsTheCardSaysIt(double minutes, string text) => Assert.Equal(text, WaitedOn.Span(Min(minutes)));

    // ---------------------------------------------------------------- the digest

    private static DigestInput Digest(WaitedOn? waited)
    {
        var t0 = At("10:00");
        var thread = new List<Message>
        {
            new(1, "agent.instruction.Alpha/Manager", JsonSerializer.Serialize(new { text = "ship it" }), MessageTypes.PersonSource, 1, null, 0, t0),
            new(2, MessageTypes.DeliverableCompleted, JsonSerializer.Serialize(new { delivered = "shipped" }), "Alpha/Manager", 1, 1, 1, t0.AddHours(3)),
        };
        return new DigestInput(1, "Alpha", "completed", thread, [], [], [], new HashSet<string>(), t0.AddHours(4), "Manager", waited);
    }

    [Fact]
    public void TheDigest_NamesTheMemberWaitedOnMost_AndLeavesItOutWhenNone()
    {
        var text = DeliverableDigest.Build(Digest(new WaitedOn("TesterYuki", Min(130)))).Text;
        var lines = text.Split('\n');
        Assert.Contains("Most waited on: TesterYuki (2 h 10 m)", lines);
        Assert.Equal(3, Array.IndexOf(lines, "Most waited on: TesterYuki (2 h 10 m)")); // right after the counts
        Assert.DoesNotContain("waited on", DeliverableDigest.Build(Digest(null)).Text, StringComparison.OrdinalIgnoreCase);
    }
}
