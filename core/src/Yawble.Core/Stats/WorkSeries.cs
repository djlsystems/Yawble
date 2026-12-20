using System.Globalization;
using Yawble.Core.Bus;

namespace Yawble.Core.Stats;

/// <summary>A bad stats.workSeries argument (bucket, from, to, tz): a bad-request error, never a crash.</summary>
public sealed class WorkSeriesRefusal(string message) : Exception(message);

/// <summary>One deliverable as the series counts it: when it began, when it ended (null while open) and how (its end state).</summary>
/// <param name="Ended">null while open; "completed", or "closed" (closed or expired).</param>
public sealed record SeriesDeliverable(long Id, DateTimeOffset First, DateTimeOffset? End, string? Ended);

/// <summary>A stretch of work: an agent's run or a script's run, from its start to its end (null: still running, counted up to now).</summary>
/// <param name="Member">The member whose run it is (an agent's run); null when not known, then the span counts as its own agent.</param>
public sealed record SeriesSpan(DateTimeOffset Start, DateTimeOffset? End, long? Member = null);

/// <summary>
/// One bucket of the series: its start (a UTC instant), its deliverables by state, the agent and script time in it, and of
/// the agents' runs in it: the clock time at least one was going (<paramref name="BusyMs"/>, the union of their spans, never
/// more than the bucket's length), the distinct members that ran (<paramref name="Agents"/>) and the most runs going at one
/// moment (<paramref name="PeakAgents"/>).
/// </summary>
public sealed record SeriesBucket(DateTimeOffset Start, DateTimeOffset End, int Open, int Completed, int Closed, long AgentMs, long ScriptMs,
    long BusyMs = 0, int Agents = 0, int PeakAgents = 0, long HostMs = 0);

/// <summary>
/// stats.workSeries' periods and sums. Buckets start at local midnight in the zone (a week on Monday, a month on its 1st, a
/// quarter on January, April, July or October 1st, a year on January 1st) and are returned as UTC instants, so every
/// computer asked with the same zone gives the same starts. A day across a DST change is 23 or 25 hours long.
/// </summary>
public static class WorkSeries
{
    public const string Day = "day", Week = "week", Month = "month", Quarter = "quarter", Year = "year";

    public static readonly IReadOnlyList<string> Buckets = [Day, Week, Month, Quarter, Year];

    /// <summary>The most buckets one call returns: a longer range needs a larger bucket.</summary>
    public const int MaxBuckets = 1000;

    /// <summary>The years a from or to may be in (so no bucket's start or end falls outside what a date can hold).</summary>
    public const int MinYear = 1970, MaxYear = 2999;

    /// <summary>The bucket for a range when the call names none: day up to 30 days, week up to 183 days (about six months), month up to 731 days (two years), else quarter.</summary>
    public static string DefaultBucket(DateTimeOffset from, DateTimeOffset to)
    {
        var days = (to - from).TotalDays;
        return days <= 30 ? Day : days <= 183 ? Week : days <= 731 ? Month : Quarter;
    }

    /// <summary>The bucket named by the call (lower case, exactly one of <see cref="Buckets"/>), or the default for the range when it names none.</summary>
    public static string BucketOf(string? bucket, DateTimeOffset from, DateTimeOffset to)
    {
        if (bucket is null) return DefaultBucket(from, to);
        return Buckets.Contains(bucket, StringComparer.Ordinal) ? bucket : throw new WorkSeriesRefusal($"bucket must be one of {string.Join(", ", Buckets)}");
    }

    /// <summary>
    /// A from or to as the call gives it: a date alone (yyyy-MM-dd: that day in the zone; as the end of the range, the
    /// whole day), or an ISO 8601 instant with its offset or Z. Anything else is refused.
    /// </summary>
    public static DateTimeOffset ParseBound(string? text, string name, TimeZoneInfo zone, bool end)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new WorkSeriesRefusal($"{name} is required (a date yyyy-MM-dd or an ISO 8601 time with its offset)");
        var s = text.Trim();
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return InRange(date.Year) ? LocalMidnight(end ? date.AddDays(1) : date, zone) : throw OutOfRange();
        // An instant must say where it is: a time with no offset is refused rather than guessed.
        if (s.Length > 10 && (s.EndsWith('Z') || s.EndsWith('z') || HasOffset(s))
            && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return InRange(at.UtcDateTime.Year) ? at : throw OutOfRange();
        throw new WorkSeriesRefusal($"{name} must be a date (yyyy-MM-dd) or an ISO 8601 time with its offset, like 2026-11-01T00:00:00Z");

        static bool InRange(int year) => year is >= MinYear and <= MaxYear;
        WorkSeriesRefusal OutOfRange() => new($"{name} must be between the years {MinYear} and {MaxYear}");

        static bool HasOffset(string v) => v.Length >= 6 && (v[^6] is '+' or '-') && v[^3] == ':';
    }

    /// <summary>
    /// The buckets' boundaries from the one holding <paramref name="from"/> until one reaches <paramref name="to"/>: n starts
    /// and the last bucket's end (n + 1 instants). At least one bucket; more than <see cref="MaxBuckets"/> is refused.
    /// </summary>
    public static IReadOnlyList<DateTimeOffset> Boundaries(DateTimeOffset from, DateTimeOffset to, string bucket, TimeZoneInfo zone)
    {
        if (from > to) throw new WorkSeriesRefusal("from must not be after to");
        var date = Floor(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime), bucket);
        var list = new List<DateTimeOffset> { LocalMidnight(date, zone) };
        do
        {
            if (list.Count > MaxBuckets) throw new WorkSeriesRefusal($"that is more than {MaxBuckets} {bucket}s: choose a larger bucket or a shorter range");
            date = Next(date, bucket);
            list.Add(LocalMidnight(date, zone));
        }
        while (list[^1] < to);
        return list;
    }

    /// <summary>The first day of the bucket holding <paramref name="d"/>.</summary>
    internal static DateOnly Floor(DateOnly d, string bucket) => bucket switch
    {
        Day => d,
        Week => d.AddDays(-(((int)d.DayOfWeek + 6) % 7)), // Monday
        Month => new DateOnly(d.Year, d.Month, 1),
        Quarter => new DateOnly(d.Year, (d.Month - 1) / 3 * 3 + 1, 1),
        Year => new DateOnly(d.Year, 1, 1),
        _ => throw new WorkSeriesRefusal($"bucket must be one of {string.Join(", ", Buckets)}"),
    };

    private static DateOnly Next(DateOnly d, string bucket) => bucket switch
    {
        Day => d.AddDays(1),
        Week => d.AddDays(7),
        Month => d.AddMonths(1),
        Quarter => d.AddMonths(3),
        _ => d.AddYears(1),
    };

    /// <summary>
    /// The instant a day starts in the zone: its local midnight; where midnight is skipped (a DST change at midnight) the
    /// first local time that exists; where it comes twice, the first of them.
    /// </summary>
    public static DateTimeOffset LocalMidnight(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(15);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>The local day holding <paramref name="at"/> in the zone: [its local midnight, the next local midnight), as UTC instants.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) DayOf(DateTimeOffset at, TimeZoneInfo zone)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        return (LocalMidnight(date, zone), LocalMidnight(date.AddDays(1), zone));
    }

    /// <summary>
    /// Where an ended deliverable's end counts in the series: its span's end, else its end message's time, never before it
    /// began (as <see cref="Sum"/> places it); null while open.
    /// </summary>
    public static DateTimeOffset? EndOf(DeliverableHead head) =>
        !head.Ended ? null : (head.SpanEnd ?? head.EndAt) is { } e ? (e < head.First ? head.First : e) : null;

    /// <summary>
    /// A completed deliverable (<paramref name="status"/>) whose end (<see cref="EndOf"/>) falls in <paramref name="day"/>
    /// (<see cref="DayOf"/>): what the series' Day bucket for that day counts as completed.
    /// </summary>
    public static bool CompletedIn(DeliverableHead head, string status, (DateTimeOffset Start, DateTimeOffset End) day) =>
        status == DeliverableStatuses.Completed && EndOf(head) is { } end && end >= day.Start && end < day.End;

    /// <summary>
    /// The series: each deliverable in every bucket it was open in or ended in (in the bucket it ended in by its end state,
    /// in the buckets before as open), and the agent and script time in each bucket (a span crossing a boundary is split
    /// across the buckets; one still running counts up to <paramref name="now"/>), and of the agents' runs in each bucket
    /// the busy time, the distinct members and the most going at once (<see cref="Concurrency"/>).
    /// </summary>
    public static IReadOnlyList<SeriesBucket> Sum(IReadOnlyList<DateTimeOffset> bounds, IEnumerable<SeriesDeliverable> deliverables,
        IEnumerable<SeriesSpan> agentRuns, IEnumerable<SeriesSpan> scriptRuns, DateTimeOffset now, IEnumerable<SeriesSpan>? hostRuns = null)
    {
        var n = bounds.Count - 1;
        var open = new int[n];
        var completed = new int[n];
        var closed = new int[n];
        var agent = new long[n];
        var script = new long[n];
        foreach (var d in deliverables)
        {
            // An end recorded before the start (an expiry's endedAt) ends it where it began.
            var end = d.End ?? now;
            if (end < d.First) end = d.First;
            for (var i = 0; i < n; i++)
            {
                if (d.First >= bounds[i + 1] || end < bounds[i]) continue;
                var endsHere = d.End is not null && end >= bounds[i] && end < bounds[i + 1];
                if (endsHere && d.Ended == "completed") completed[i]++;
                else if (endsHere && d.Ended is not null) closed[i]++;
                else open[i]++;
            }
        }
        var agentList = agentRuns as IReadOnlyCollection<SeriesSpan> ?? [.. agentRuns];
        Spread(agentList, agent);
        Spread(scriptRuns, script);
        // Host task runs add up as they are (parallel runs sum) and never touch the agents' lines.
        var host = new long[n];
        if (hostRuns is not null) Spread(hostRuns, host);
        return [.. Enumerable.Range(0, n).Select(i =>
        {
            var (busy, agents, peak) = Concurrency(agentList, bounds[i], bounds[i + 1], now);
            // Each span's time is rounded down on its own, so the union is held to the sum as well.
            return new SeriesBucket(bounds[i], bounds[i + 1], open[i], completed[i], closed[i], agent[i], script[i], Math.Min(busy, agent[i]), agents, peak, host[i]);
        })];

        void Spread(IEnumerable<SeriesSpan> spans, long[] into)
        {
            foreach (var s in spans)
            {
                var end = s.End ?? now;
                for (var i = 0; i < n; i++)
                {
                    var a = s.Start > bounds[i] ? s.Start : bounds[i];
                    var b = end < bounds[i + 1] ? end : bounds[i + 1];
                    if (b > a) into[i] += (long)(b - a).TotalMilliseconds;
                }
            }
        }
    }

    /// <summary>
    /// The runs in one bucket [<paramref name="start"/>, <paramref name="end"/>), each clipped to it (one still running up to
    /// <paramref name="now"/>; one with no time in the bucket left out): the milliseconds at least one was going (the union of
    /// the clipped spans, at most the bucket's length), the distinct members, and the most going at one moment (a run ending
    /// at the instant another starts does not overlap it).
    /// </summary>
    internal static (long BusyMs, int Agents, int PeakAgents) Concurrency(IEnumerable<SeriesSpan> spans, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        var clipped = new List<(DateTimeOffset A, DateTimeOffset B)>();
        var members = new HashSet<long>();
        var unknown = 0;
        foreach (var s in spans)
        {
            var a = s.Start > start ? s.Start : start;
            var stop = s.End ?? now;
            var b = stop < end ? stop : end;
            if (b <= a) continue;
            clipped.Add((a, b));
            if (s.Member is { } m) members.Add(m);
            else unknown++;
        }
        if (clipped.Count == 0) return (0, 0, 0);

        clipped.Sort((x, y) => x.A.CompareTo(y.A));
        var busy = TimeSpan.Zero;
        var (runA, runB) = clipped[0];
        foreach (var (a, b) in clipped.Skip(1))
        {
            if (a > runB) { busy += runB - runA; (runA, runB) = (a, b); }
            else if (b > runB) runB = b;
        }
        busy += runB - runA;

        // Ends sort before starts at the same instant, so back-to-back runs never count as two at once.
        var events = clipped.SelectMany(c => new[] { (At: c.A, Step: 1), (At: c.B, Step: -1) })
            .OrderBy(e => e.At).ThenBy(e => e.Step);
        int going = 0, peak = 0;
        foreach (var e in events)
        {
            going += e.Step;
            if (going > peak) peak = going;
        }
        var length = (long)(end - start).TotalMilliseconds;
        return (Math.Min((long)busy.TotalMilliseconds, length), members.Count + unknown, peak);
    }

    /// <summary>A bucket's start on the wire: a UTC instant to the second, the same text on every computer.</summary>
    public static string Wire(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The series' end state of a deliverable from the page's status: completed, closed (closed or expired), or null while open.</summary>
    public static string? EndedOf(string status) => status switch
    {
        DeliverableStatuses.Completed => "completed",
        DeliverableStatuses.Closed or DeliverableStatuses.Expired => "closed",
        _ => null,
    };
}
