using System.Globalization;
using Yawble.Core.Stats;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// stats.workSeries' busy time, agents and peak agents per bucket, on WorkSeries.Sum itself: busyMs is the union of the
/// agents' runs clipped to the bucket (never their sum, never more than the bucket's real length), agents the distinct
/// members with a run in it, peakAgents the most runs going at one moment (an end and a start at one instant do not overlap).
/// </summary>
public class WorkSeriesConcurrencyTests
{
    private static DateTimeOffset U(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static TimeZoneInfo Zone(string iana) => IanaZones.Find(iana) ?? throw new InvalidOperationException($"no zone {iana}");

    private static long H(double hours) => (long)(hours * 3_600_000);

    private static long Min(double minutes) => (long)(minutes * 60_000);

    private static IReadOnlyList<DateTimeOffset> UtcDays(string from, string to) =>
        WorkSeries.Boundaries(U(from), U(to), WorkSeries.Day, TimeZoneInfo.Utc);

    private static SeriesSpan Run(string start, string? end, long member) => new(U(start), end is null ? null : U(end), member);

    [Fact]
    public void OverlappingRuns_BusyIsTheUnion_PeakIsHowManyAtOnce()
    {
        var bounds = UtcDays("2026-11-18T00:00:00Z", "2026-11-18T12:00:00Z");
        var series = WorkSeries.Sum(bounds, [],
        [
            Run("2026-11-18T09:00:00Z", "2026-11-18T11:00:00Z", 1),
            Run("2026-11-18T10:00:00Z", "2026-11-18T12:00:00Z", 2),
            Run("2026-11-18T10:30:00Z", "2026-11-18T10:45:00Z", 3),
        ], [], U("2026-11-20T00:00:00Z"));
        var b = Assert.Single(series);
        Assert.Equal(H(2 + 2) + Min(15), b.AgentMs);
        Assert.Equal(H(3), b.BusyMs);          // 09:00 to 12:00, not the 4 h 15 min summed
        Assert.Equal(3, b.Agents);
        Assert.Equal(3, b.PeakAgents);         // 10:30 to 10:45 all three
        Assert.True(b.BusyMs <= b.AgentMs);
    }

    [Fact]
    public void BackToBackRuns_AreNeverTwoAtOnce_AndBusyIsTheirSum()
    {
        var bounds = UtcDays("2026-11-18T00:00:00Z", "2026-11-18T12:00:00Z");
        var series = WorkSeries.Sum(bounds, [],
        [
            Run("2026-11-18T09:00:00Z", "2026-11-18T10:00:00Z", 1),
            Run("2026-11-18T10:00:00Z", "2026-11-18T11:00:00Z", 2),
            Run("2026-11-18T11:00:00Z", "2026-11-18T11:30:00Z", 3),
        ], [], U("2026-11-20T00:00:00Z"));
        var b = Assert.Single(series);
        Assert.Equal(H(2.5), b.BusyMs);
        Assert.Equal(b.AgentMs, b.BusyMs);
        Assert.Equal(3, b.Agents);
        Assert.Equal(1, b.PeakAgents);
    }

    [Fact]
    public void OneMemberTwice_IsOneAgent_ButTwoRunsAtOnce()
    {
        var bounds = UtcDays("2026-11-18T00:00:00Z", "2026-11-18T12:00:00Z");
        var series = WorkSeries.Sum(bounds, [],
        [
            Run("2026-11-18T09:00:00Z", "2026-11-18T10:00:00Z", 7),
            Run("2026-11-18T09:30:00Z", "2026-11-18T10:30:00Z", 7),
            Run("2026-11-18T15:00:00Z", "2026-11-18T16:00:00Z", 7),
        ], [], U("2026-11-20T00:00:00Z"));
        var b = Assert.Single(series);
        Assert.Equal(1, b.Agents);
        Assert.Equal(2, b.PeakAgents);
        Assert.Equal(H(1.5) + H(1), b.BusyMs);
    }

    [Fact]
    public void ARunStillGoing_CountsUpToNow_AndNotInTheBucketsAfter()
    {
        var bounds = UtcDays("2026-11-18T00:00:00Z", "2026-11-20T12:00:00Z"); // 18, 19, 20
        var now = U("2026-11-19T10:00:00Z");
        var series = WorkSeries.Sum(bounds, [],
        [
            Run("2026-11-18T22:00:00Z", null, 1),
            Run("2026-11-19T09:00:00Z", null, 2),
        ], [], now);
        Assert.Equal([H(2), H(10), 0L], series.Select(b => b.BusyMs));
        Assert.Equal([H(2), H(10 + 1), 0L], series.Select(b => b.AgentMs));
        Assert.Equal([1, 2, 0], series.Select(b => b.Agents));
        Assert.Equal([1, 2, 0], series.Select(b => b.PeakAgents));
    }

    [Fact]
    public void ARunCrossingLocalMidnight_IsSplitBetweenBothLocalDays()
    {
        var ny = Zone("America/New_York");
        var bounds = WorkSeries.Boundaries(WorkSeries.ParseBound("2026-11-17", "from", ny, end: false),
            WorkSeries.ParseBound("2026-11-18", "to", ny, end: true), WorkSeries.Day, ny);
        Assert.Equal(U("2026-11-18T05:00:00Z"), bounds[1]); // midnight in New York (EST)
        // 23:30 to 00:30 New York time: in UTC both ends are on the 18th, but it is two local days.
        var series = WorkSeries.Sum(bounds, [], [Run("2026-11-18T04:30:00Z", "2026-11-18T05:30:00Z", 1)], [], U("2026-11-20T00:00:00Z"));
        Assert.Equal([Min(30), Min(30)], series.Select(b => b.BusyMs));
        Assert.Equal([1, 1], series.Select(b => b.Agents));
        Assert.Equal([1, 1], series.Select(b => b.PeakAgents));
    }

    [Fact]
    public void ARunEndingAtABucketsStart_IsNotInThatBucket()
    {
        var bounds = UtcDays("2026-11-18T00:00:00Z", "2026-11-19T12:00:00Z"); // 18, 19
        var series = WorkSeries.Sum(bounds, [],
        [
            Run("2026-11-18T20:00:00Z", "2026-11-19T00:00:00Z", 1),
            Run("2026-11-19T00:00:00Z", "2026-11-19T01:00:00Z", 2),
            Run("2026-11-18T10:00:00Z", "2026-11-18T10:00:00Z", 3), // no time at all
        ], [], U("2026-11-20T00:00:00Z"));
        Assert.Equal([1, 1], series.Select(b => b.Agents));
        Assert.Equal([1, 1], series.Select(b => b.PeakAgents));
        Assert.Equal([H(4), H(1)], series.Select(b => b.BusyMs));
    }

    /// <summary>America/New_York in 2026: back to EST on 1 November (a 25-hour day), forward to EDT on 8 March (23 hours).</summary>
    [Theory]
    [InlineData("2026-11-01", 25)]
    [InlineData("2026-03-08", 23)]
    public void OnADstDay_AnAllDayRunIsTheDaysRealLength_AndBusyNeverMore(string day, int hours)
    {
        var ny = Zone("America/New_York");
        var from = WorkSeries.ParseBound(day, "from", ny, end: false);
        var to = WorkSeries.ParseBound(day, "to", ny, end: true);
        var bounds = WorkSeries.Boundaries(from, to, WorkSeries.Day, ny);
        Assert.Equal(2, bounds.Count);
        Assert.Equal(TimeSpan.FromHours(hours), bounds[1] - bounds[0]);

        // Three agents over the whole day and beyond it, one of them twice: busy is the day's length, not 24 h, not the sum.
        var before = bounds[0].AddHours(-3);
        var after = bounds[1].AddHours(3);
        var series = WorkSeries.Sum(bounds, [],
        [
            new SeriesSpan(before, after, 1),
            new SeriesSpan(before, after, 2),
            new SeriesSpan(bounds[0].AddHours(1), bounds[0].AddHours(2), 2),
            new SeriesSpan(bounds[0].AddHours(5), null, 3),
        ], [], after);
        var b = Assert.Single(series);
        Assert.Equal(H(hours), b.BusyMs);
        Assert.Equal(H(hours * 2 + 1 + (hours - 5)), b.AgentMs);
        Assert.Equal(3, b.Agents);
        Assert.Equal(3, b.PeakAgents);

        // One agent over that day alone is the day's real hours.
        var alone = Assert.Single(WorkSeries.Sum(bounds, [], [new SeriesSpan(before, after, 1)], [], after));
        Assert.Equal((H(hours), H(hours), 1, 1), (alone.BusyMs, alone.AgentMs, alone.Agents, alone.PeakAgents));
    }

    [Fact]
    public void EveryBucket_KeepsBusyWithinItsLength_AndWithinAgentTime()
    {
        var ny = Zone("America/New_York");
        var bounds = WorkSeries.Boundaries(WorkSeries.ParseBound("2026-10-25", "from", ny, end: false),
            WorkSeries.ParseBound("2026-11-08", "to", ny, end: true), WorkSeries.Day, ny);
        var random = new Random(1144);
        var spans = new List<SeriesSpan>();
        for (var i = 0; i < 200; i++)
        {
            var start = bounds[0].AddMinutes(random.Next(0, 15 * 24 * 60));
            DateTimeOffset? end = random.Next(10) == 0 ? null : start.AddMinutes(random.Next(0, 3 * 24 * 60));
            spans.Add(new SeriesSpan(start, end, random.Next(1, 6)));
        }
        var series = WorkSeries.Sum(bounds, [], spans, [], bounds[^1].AddDays(-2));
        Assert.All(series, b =>
        {
            Assert.InRange(b.BusyMs, 0, (long)(b.End - b.Start).TotalMilliseconds);
            Assert.True(b.BusyMs <= b.AgentMs);
            Assert.InRange(b.Agents, 0, 5);
            Assert.True(b.PeakAgents >= (b.BusyMs > 0 ? 1 : 0));
            Assert.Equal(b.BusyMs == 0, b.Agents == 0);
        });
    }

    [Fact]
    public void NoRuns_GivesZeros()
    {
        var b = Assert.Single(WorkSeries.Sum(UtcDays("2026-11-18T00:00:00Z", "2026-11-18T01:00:00Z"), [], [], [], U("2026-11-20T00:00:00Z")));
        Assert.Equal((0L, 0, 0), (b.BusyMs, b.Agents, b.PeakAgents));
    }
}
