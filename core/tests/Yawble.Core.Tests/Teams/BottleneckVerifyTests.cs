using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Board;
using Xunit;

namespace Yawble.Core.Tests.Teams;

public class BottleneckVerifyTests
{
    private static MemberStatus M(string name, string state = "idle", int queued = 0, string role = "member") =>
        new(name, role, state, null, queued, null);

    [Fact]
    public void MixedClosingRolesChooseMostQueuedThenOrdinalName()
    {
        Assert.Equal("ReviewerAmy has 3 cards queued; 2 developers idle: hire a reviewer?",
            Bottleneck.Line([M("TesterZed", "running", 2), M("ReviewerAmy", "running", 3), M("DeveloperAda"), M("DeveloperBo")]));
        Assert.Equal("ReviewerAmy has 2 cards queued; 1 developer idle: hire a reviewer?",
            Bottleneck.Line([M("TesterZed", "running", 2), M("ReviewerAmy", "running", 2), M("DeveloperAda")]));
        Assert.Equal("TesterAmy has 2 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([M("Testeramy", "running", 9), M("TesterZed", "running", 2), M("TesterAmy", "running", 2), M("DeveloperAda")]));
    }

    [Theory]
    [InlineData("DeveloperTesterson", "Developer")]
    [InlineData("Testerless", null)]
    [InlineData("SeniorTesterAmy", null)]
    [InlineData("TesterDeveloperAmy", "Tester")]
    public void OnlyTheJobPrefixCounts(string name, string? expected) => Assert.Equal(expected, Bottleneck.JobWord(name));

    [Fact]
    public void ManagerAndLookalikeNamesCannotCreateOrSuppressALine()
    {
        Assert.Null(Bottleneck.Line([M("Testerless", "running", 5), M("DeveloperTesterson")]));
        Assert.Null(Bottleneck.Line([M("TesterAmy", "running", 2), M("DeveloperAda", role: "manager")]));
        Assert.Equal("TesterAmy has 2 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([M("TesterAmy", "running", 2), M("ReviewerBo", role: "manager"), M("Testerless"), M("DeveloperTesterson")]));
        Assert.Null(Bottleneck.Line([M("TesterAmy", "running", 2), M("DeveloperAda", "queued"), M("DeveloperBo", queued: 1)]));
    }

    [Theory]
    [InlineData(0, "0 s")]
    [InlineData(999, "0 s")]
    [InlineData(59000, "59 s")]
    [InlineData(90061000, "25 h 1 m")]
    public void WaitDurationsIncludeSubMinuteAndMultipleDays(long ms, string expected) => Assert.Equal(expected, WaitedOn.Span(ms));

    [Fact]
    public void ZeroLengthWaitIsAbsentAndSplitWaitTieUsesOrdinalName()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        CardTimeline Card(long id, string member, int from, int to) => TimelineCalculator.Card(
            new CardTimelineInput(id, member, "verify", start.AddMinutes(from), start.AddMinutes(from), null, null, false,
                [new(start.AddMinutes(from), TimeCategories.WaitingOnTeammate, false, member),
                 new(start.AddMinutes(to), TimeCategories.WasDone, true, member)], [], [], [], []), start.AddHours(1));
        DeliverableTimeline Run(params CardTimeline[] cards) => TimelineCalculator.Deliverable(
            new DeliverableTimelineInput(1, start, [new(start.AddHours(1), "completed")], cards, []), start.AddHours(1));
        var zero = Run(Card(1, "TesterZero", 0, 0));
        Assert.Null(zero.Time.MostWaitedOn);
        Assert.False(zero.Time.ToJson().ContainsKey("mostWaitedOn"));
        var tie = Run(Card(1, "TesterZed", 0, 10), Card(2, "TesterAmy", 10, 20));
        Assert.Equal(new WaitedOn("TesterAmy", 600000), tie.Time.MostWaitedOn);
        Assert.Contains("Most waited on: TesterAmy (10 m 0 s)", BoardTimeline.Describe(tie.Time));
    }
}
