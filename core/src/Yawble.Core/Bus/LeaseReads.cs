using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>
/// A run that holds the lease or waits for it: what for, since when, and its use in the history. Since is the clock time
/// people read; SinceStamp is the same moment as the clock's timestamp, which the time held is measured from.
/// </summary>
internal sealed record LeaseHold(RunContext Run, string What, DateTimeOffset Since, long SinceStamp, LeaseUse Use);

/// <summary>
/// One use of the lease, for deliverable_digest: asked, given, given back. Kept in memory like the lease itself
/// (the newest <see cref="HeavyLease.LeaseHistoryMax"/>), so a restart forgets them.
/// </summary>
internal sealed class LeaseUse(long runId, long deliverable, string member, string what, DateTimeOffset askedAt)
{
    public long RunId { get; } = runId;
    public long Deliverable { get; } = deliverable;
    public string Member { get; } = member;
    public string What { get; } = what;
    public DateTimeOffset AskedAt { get; } = askedAt;
    public DateTimeOffset? GrantedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}

/// <summary>One wait in the lease's queue: from asking to being given it or leaving (null: still waiting).</summary>
internal readonly record struct LeaseWait(DateTimeOffset AskedAt, DateTimeOffset? End);

/// <summary>
/// What is read of the heavy-work lease from the holders, the queue and the waits given: a member's place, the
/// screens' snapshot, and a run's waits as spans of its time. Nothing here keeps or changes state.
/// </summary>
internal static class LeaseReads
{
    internal static List<ActivitySpan> LeaseWaitSpans(IEnumerable<LeaseWait> waits, DateTimeOffset now)
    {
        var spans = new List<ActivitySpan>();
        foreach (var w in waits)
        {
            var end = w.End ?? now;
            if (end > w.AskedAt) spans.Add(new ActivitySpan(w.AskedAt, end));
        }
        return spans;
    }

    /// <summary>
    /// A run's stalls and lease waits for the board's time: what its idle clock keeps, with its waits in the lease's
    /// queue (<paramref name="waits"/>) and the wait of work put back for the lease before the run (RunContext.PutBackWait)
    /// added to the holds, and overlapping or touching holds joined into one.
    /// </summary>
    internal static RunActivitySpans ActivityOf(RunContext run, List<ActivitySpan> waits, DateTimeOffset now)
    {
        if (run.PutBackWait is { } putBack && putBack.End > putBack.Start) waits = [putBack, .. waits];
        var spans = run.IdleClock?.Spans(now) ?? RunActivitySpans.None;
        return waits.Count == 0 ? spans : new RunActivitySpans(spans.Stalls, JoinSpans([.. spans.Holds, .. waits]));
    }

    /// <summary>Spans in start order, those that overlap or touch joined into one.</summary>
    internal static IReadOnlyList<ActivitySpan> JoinSpans(IEnumerable<ActivitySpan> spans)
    {
        var joined = new List<ActivitySpan>();
        foreach (var s in spans.OrderBy(s => s.Start))
        {
            if (joined.Count > 0 && s.Start <= joined[^1].End)
            {
                if (s.End > joined[^1].End) joined[^1] = joined[^1] with { End = s.End };
            }
            else joined.Add(s);
        }
        return joined;
    }

    internal static LeaseSnapshot LeaseSnapshot(int limit, IReadOnlyList<LeaseHold> holders, IReadOnlyList<LeaseHold> queue)
    {
        static string Iso(DateTimeOffset t) => t.ToString("O", CultureInfo.InvariantCulture);
        return new LeaseSnapshot(limit,
            [.. holders.Select(h => new LeaseEntry(h.Run.Member.Team, h.Run.Member.Name, h.What, Iso(h.Since)))],
            [.. queue.Select((q, i) => new LeaseEntry(q.Run.Member.Team, q.Run.Member.Name, q.What, Iso(q.Since), i + 1))]);
    }

    /// <summary>"holding" / "waiting" for a member's card (null: neither), with what for and the queue position, among the holders and the queue given.</summary>
    internal static (string State, string What, int? Position)? LeaseOf(long memberId, IReadOnlyList<LeaseHold> holders, IReadOnlyList<LeaseHold> queue)
    {
        if (holders.FirstOrDefault(h => h.Run.Member.Id == memberId) is { } h) return ("holding", h.What, null);
        for (var i = 0; i < queue.Count; i++)
            if (queue[i].Run.Member.Id == memberId) return ("waiting", queue[i].What, i + 1);
        return null;
    }
}
