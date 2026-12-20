using Yawble.Core.Stats;

namespace Yawble.Core.Bus;

/// <summary>A deliverable the Deliverables page's filters keep: its head, its team and the page's status of it.</summary>
public sealed record MatchedDeliverable(DeliverableHead Head, long TeamId, string Status);

/// <summary>stats.workSeries' answer: the buckets, the bucket used, the zone and the core's now.</summary>
public sealed record WorkSeriesPage(IReadOnlyList<SeriesBucket> Buckets, string Bucket, DateTimeOffset Now);

public sealed partial class BusScreens
{
    /// <summary>
    /// stats.workSeries: the deliverables deliverables.list shows for the same filter (<paramref name="teamId"/>,
    /// <paramref name="q"/>, <paramref name="state"/>, <paramref name="include"/>, <paramref name="retros"/>; the same reader,
    /// without its row cap), counted per bucket, with their agents' run time, busy time, distinct members and most runs at once; and the script run time of those deliverables, or
    /// of the filter's teams for a run tied to none. One read of the database, without the gate.
    /// </summary>
    /// <param name="bucket">The bucket the call names, or null for the range's default (<see cref="WorkSeries.DefaultBucket"/>).</param>
    public Task<WorkSeriesPage> WorkSeriesAsync(long? teamId, string? q, string? state, Func<long, bool>? include, bool retros,
        DateTimeOffset from, DateTimeOffset to, string? bucket, TimeZoneInfo zone, CancellationToken ct)
    {
        DeliverableStatuses.StateFilterMatches(state, DeliverableStatuses.Running); // a bad filter is refused before anything is read
        var used = WorkSeries.BucketOf(bucket, from, to);
        var bounds = WorkSeries.Boundaries(from, to, used, zone);
        return ReadAsync((store, view) =>
        {
            var now = store.Clock.GetUtcNow();
            var matched = _page.MatchAll(store, view, teamId, q, state, include, retros);
            var ids = matched.Select(m => m.Head.Id).ToHashSet();
            var deliverables = matched.Select(m => new SeriesDeliverable(m.Head.Id, m.Head.First,
                WorkSeries.EndOf(m.Head), m.Head.Ended ? WorkSeries.EndedOf(m.Status) : null));
            var agent = store.AgentRunSpans(ids).Select(r => new SeriesSpan(r.Start, r.End, r.Member));
            // A script run tied to a deliverable counts with it (when the filter keeps it); one tied to none, with its team.
            var teams = teamId is { } t ? new HashSet<long> { t } : store.Teams().Select(x => x.Id).ToHashSet();
            var scripts = store.ScriptRunSpans()
                .Where(s => s.Deliverable is { } d ? ids.Contains(d) : teams.Contains(s.TeamId))
                .Select(s => new SeriesSpan(s.Start, s.End));
            // Host task runs are attributed the same way as script runs.
            var hosts = store.HostRunSeriesSpans()
                .Where(h => h.Deliverable is { } d ? ids.Contains(d) : teams.Contains(h.TeamId))
                .Select(h => new SeriesSpan(h.Start, h.End));
            return new WorkSeriesPage(WorkSeries.Sum(bounds, [.. deliverables], [.. agent], [.. scripts], now, [.. hosts]), used, now);
        }, ct);
    }
}
