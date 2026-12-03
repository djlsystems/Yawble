using Yawble.Core.Stats;
using Xunit;

namespace Yawble.Core.Tests.Stats;

public class WorkSeriesBoundaryProbeTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(10, 9)]
    [InlineData(10, 10)]
    [InlineData(-3, -1)]
    [InlineData(24, 25)]
    public void SpansWithoutPositiveIntersectionHaveNoAgentMetrics(int start, int end)
    {
        var b = Assert.Single(WorkSeries.Sum([Start, Start.AddDays(1)], [],
            [new SeriesSpan(Start.AddHours(start), Start.AddHours(end), 1)], [], Start.AddHours(12)));
        Assert.Equal((0L, 0L, 0, 0), (b.AgentMs, b.BusyMs, b.Agents, b.PeakAgents));
    }

    [Fact]
    public void RunningSpanStartingAfterNowHasNoAgentMetrics()
    {
        var b = Assert.Single(WorkSeries.Sum([Start, Start.AddDays(1)], [],
            [new SeriesSpan(Start.AddHours(15), null, 1)], [], Start.AddHours(12)));
        Assert.Equal((0L, 0L, 0, 0), (b.AgentMs, b.BusyMs, b.Agents, b.PeakAgents));
    }

    [Theory]
    [InlineData("2026-03-08", 23)]
    [InlineData("2026-11-01", 25)]
    public void ThousandsOfOverlappingRunsRespectRealDayLength(string day, int hours)
    {
        var zone = IanaZones.Find("America/New_York")!;
        var bounds = WorkSeries.Boundaries(WorkSeries.ParseBound(day, "from", zone, false),
            WorkSeries.ParseBound(day, "to", zone, true), WorkSeries.Day, zone);
        var runs = Enumerable.Range(0, 1501).Select(i => new SeriesSpan(bounds[0].AddHours(-1), bounds[1].AddHours(1), i % 11));
        var b = Assert.Single(WorkSeries.Sum(bounds, [], runs, [], bounds[1].AddDays(1)));
        var length = hours * 3_600_000L;
        Assert.Equal((length * 1501, length, 11, 1501), (b.AgentMs, b.BusyMs, b.Agents, b.PeakAgents));
        Assert.True(b.BusyMs <= b.AgentMs);
        Assert.Equal(length, (long)(b.End - b.Start).TotalMilliseconds);
    }
}
