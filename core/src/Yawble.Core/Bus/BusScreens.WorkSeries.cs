using Yawble.Core.Stats;

namespace Yawble.Core.Bus;

/// <summary>A deliverable the Deliverables page's filters keep: its head, its team and the page's status of it.</summary>
public sealed record MatchedDeliverable(DeliverableHead Head, long TeamId, string Status);

/// <summary>stats.workSeries' answer: the buckets, the bucket used, the zone and the core's now.</summary>
public sealed record WorkSeriesPage(IReadOnlyList<SeriesBucket> Buckets, string Bucket, DateTimeOffset Now)
{
    /// <summary>The teams with work in the buckets' range; null when not asked.</summary>
    public IReadOnlyList<SeriesTeam>? Teams { get; init; }

    /// <summary>The asked teams' pieces of work; null when not asked, or when there are too many.</summary>
    public IReadOnlyList<SeriesTeamRows>? Rows { get; init; }

    /// <summary>The asked teams have more than <see cref="WorkSeriesAsk.MaxRows"/> pieces of work in the range.</summary>
    public bool RowsTooMany { get; init; }
}

public sealed partial class BusScreens
{
    /// <summary>
    /// stats.workSeries: the deliverables deliverables.list shows for the same filter (<paramref name="teamId"/>,
    /// <paramref name="q"/>, <paramref name="state"/>, <paramref name="include"/>, <paramref name="retros"/>; the same reader,
    /// without its row cap), counted per bucket, with their agents' run time, busy time, distinct members and most runs at once; and the script run time of those deliverables, or
    /// of the filter's teams for a run tied to none. One read of the database, without the gate.
    /// </summary>
    /// <param name="bucket">The bucket the call names, or null for the range's default (<see cref="WorkSeries.DefaultBucket"/>).</param>
    /// <param name="ask">What the call wants beside the buckets and out of them; null: the buckets alone, of everything.</param>
    public Task<WorkSeriesPage> WorkSeriesAsync(long? teamId, string? q, string? state, Func<long, bool>? include, bool retros,
        DateTimeOffset from, DateTimeOffset to, string? bucket, TimeZoneInfo zone, CancellationToken ct, WorkSeriesAsk? ask = null)
    {
        DeliverableStatuses.StateFilterMatches(state, DeliverableStatuses.Running); // a bad filter is refused before anything is read
        var used = WorkSeries.BucketOf(bucket, from, to);
        var bounds = WorkSeries.Boundaries(from, to, used, zone);
        return ReadAsync((store, view) =>
        {
            var now = store.Clock.GetUtcNow();
            var (matched, replaced) = _page.MatchAll(store, view, teamId, q, state, include, retros);
            var ids = matched.Select(m => m.Head.Id).ToHashSet();
            // A row a deleted copy of a team left is not counted when the team came back with its own; a run tied to it is the own row's.
            long? Counted(long? deliverable) => deliverable is { } d && replaced.TryGetValue(d, out var own) ? own : deliverable;
            IReadOnlyList<DeliverableRunSpan> agent = store.AgentRunSpans([.. ids, .. replaced.Where(r => ids.Contains(r.Value)).Select(r => r.Key)]);
            if (replaced.Count > 0) agent = [.. agent.Select(r => r with { Deliverable = Counted(r.Deliverable)!.Value })];
            // A script run tied to a deliverable counts with it (when the filter keeps it); one tied to none, with its team.
            var here = store.Teams().Select(x => x.Id).ToHashSet();
            var teams = teamId is { } t ? new HashSet<long> { t } : here;
            IReadOnlyList<ScriptRunSpan> scripts = [.. store.ScriptRunSpans().Select(s => s with { Deliverable = Counted(s.Deliverable) })
                .Where(s => s.Deliverable is { } d ? ids.Contains(d) : teams.Contains(s.TeamId))];
            // Host task runs are attributed the same way as script runs.
            IReadOnlyList<HostRunSeriesSpan> every = [.. store.HostRunSeriesSpans().Select(h => h with { Deliverable = Counted(h.Deliverable) })];
            IReadOnlyList<HostRunSeriesSpan> hosts = [.. every.Where(h => h.Deliverable is { } d ? ids.Contains(d) : teams.Contains(h.TeamId))];

            SeriesPieces PiecesOf(IReadOnlyList<HostRunSeriesSpan> of) => new(store, matched, agent, scripts, of, bounds[0], bounds[^1], now);
            // Host runs stay when their team is deleted: one that came back with the team counts once too.
            if (hosts.Any(h => !here.Contains(h.TeamId))) hosts = PiecesOf(hosts).HostsOnce(every);
            var pieces = ask is null ? null : PiecesOf(hosts);
            if (pieces is not null && ask?.Except is { Count: > 0 } except) (matched, agent, scripts, hosts) = pieces.Without(except);

            var deliverables = matched.Select(m => new SeriesDeliverable(m.Head.Id, m.Head.First,
                WorkSeries.EndOf(m.Head), m.Head.Ended ? WorkSeries.EndedOf(m.Status) : null));
            var buckets = WorkSeries.Sum(bounds, [.. deliverables], [.. agent.Select(r => new SeriesSpan(r.Start, r.End, r.Member))],
                [.. scripts.Select(s => new SeriesSpan(s.Start, s.End))], now, [.. hosts.Select(h => new SeriesSpan(h.Start, h.End))]);
            var page = new WorkSeriesPage(buckets, used, now) { Teams = ask is { Teams: true } ? pieces!.Teams() : null };
            if (ask?.Rows is not { } wanted) return page;
            var rows = pieces!.Rows(wanted);
            return page with { Rows = rows, RowsTooMany = rows is null };
        }, ct);
    }

    /// <summary>
    /// The pieces of work the buckets of one call are made of, before any is left out, each with its team and its key. A
    /// deliverable, script run and host run is its own team's; an agent's run is its member's team's.
    /// </summary>
    private sealed class SeriesPieces(BusStore store, IReadOnlyList<MatchedDeliverable> matched, IReadOnlyList<DeliverableRunSpan> agent,
        IReadOnlyList<ScriptRunSpan> scripts, IReadOnlyList<HostRunSeriesSpan> hosts, DateTimeOffset lo, DateTimeOffset hi, DateTimeOffset now)
    {
        private readonly Dictionary<long, SeriesTeam> _teams = store.SeriesTeams();
        private readonly Dictionary<long, MatchedDeliverable> _matched = matched.ToDictionary(m => m.Head.Id);
        private DeliverableKeys? _keys;

        private DeliverableKeys Keys => _keys ??= new(_teams.ToDictionary(t => t.Key, t => t.Value.Uid), matched.Select(m => m.Head));

        private Guid? UidOf(long team) => _teams.TryGetValue(team, out var t) ? t.Uid : null;

        private (long Team, long? Number, bool Own) RowOf(MatchedDeliverable m) => Keys.RowOf(m.Head.Id, m.TeamId);

        private string? KeyOf(MatchedDeliverable m) => Keys.Of(m.Head.Id, m.TeamId, m.Head.First);

        private string? KeyOf(ScriptRunSpan s) => UidOf(s.TeamId) is { } uid ? WorkKeys.Of(uid, WorkKeys.Script, s.Number, s.Id, s.Start) : null;

        /// <summary>A host run's team; of one a deleted team left, which counts through its deliverable, that deliverable's.</summary>
        private long TeamOf(HostRunSeriesSpan h) =>
            !_teams.ContainsKey(h.TeamId) && h.Deliverable is { } d && _matched.TryGetValue(d, out var m) ? RowOf(m).Team : h.TeamId;

        private string? KeyOf(HostRunSeriesSpan h) => UidOf(TeamOf(h)) is { } uid ? WorkKeys.Of(uid, WorkKeys.Host, h.Number, h.Id, h.Start) : null;

        /// <summary>The host runs without those a deleted team left of which the team they count for has its own row among <paramref name="every"/>.</summary>
        public IReadOnlyList<HostRunSeriesSpan> HostsOnce(IReadOnlyList<HostRunSeriesSpan> every)
        {
            bool Left(HostRunSeriesSpan h) => !_teams.ContainsKey(h.TeamId);
            var counted = hosts.Where(Left).Select(TeamOf).ToHashSet();
            var own = every.Where(h => !Left(h) && counted.Contains(h.TeamId)).Select(KeyOf).OfType<string>().ToHashSet();
            return [.. hosts.Where(h => !Left(h) || KeyOf(h) is not { } key || !own.Contains(key))];
        }

        private string? MemberKeyOf(DeliverableRunSpan r) =>
            UidOf(r.TeamId) is { } uid ? WorkKeys.Of(uid, WorkKeys.Member, r.MemberNumber, r.Member, r.MemberCreated) : null;

        private string? KeyOf(DeliverableRunSpan r) =>
            MemberKeyOf(r) is { } member && KeyOf(_matched[r.Deliverable]) is { } deliverable ? WorkKeys.Run(deliverable, member, r.Start) : null;

        private bool Touches(DateTimeOffset start, DateTimeOffset? end) => start < hi && (end ?? now) >= lo;

        private bool Touches(MatchedDeliverable m) => Touches(m.Head.First, WorkSeries.EndOf(m.Head));

        /// <summary>Every team with a piece that touches the range, archived ones too.</summary>
        public IReadOnlyList<SeriesTeam> Teams()
        {
            var with = matched.Where(Touches).Select(m => RowOf(m).Team)
                .Concat(agent.Where(r => Touches(r.Start, r.End)).Select(r => r.TeamId))
                .Concat(scripts.Where(s => Touches(s.Start, s.End)).Select(s => s.TeamId))
                .Concat(hosts.Where(h => Touches(h.Start, h.End)).Select(TeamOf)).ToHashSet();
            return [.. _teams.Where(t => with.Contains(t.Key)).OrderBy(t => t.Key).Select(t => t.Value)];
        }

        /// <summary>
        /// The pieces of each asked team this computer has that touch the range; null when they are more than <see cref="WorkSeriesAsk.MaxRows"/>.
        /// A deliverable's end is the time it was ended, not the last activity an expired one counts to in the buckets: an
        /// expiry long after a move would else look like an end from before it.
        /// </summary>
        public IReadOnlyList<SeriesTeamRows>? Rows(IReadOnlyCollection<Guid> wanted)
        {
            var asked = _teams.Where(t => wanted.Contains(t.Value.Uid)).OrderBy(t => t.Key).ToDictionary(t => t.Key, t => t.Value.Uid);
            var d = matched.Where(m => asked.ContainsKey(RowOf(m).Team) && Touches(m)).ToLookup(m => RowOf(m).Team);
            var r = agent.Where(x => asked.ContainsKey(x.TeamId) && Touches(x.Start, x.End)).ToLookup(x => x.TeamId);
            var s = scripts.Where(x => asked.ContainsKey(x.TeamId) && Touches(x.Start, x.End)).ToLookup(x => x.TeamId);
            var h = hosts.Where(x => asked.ContainsKey(TeamOf(x)) && Touches(x.Start, x.End)).ToLookup(TeamOf);
            if (d.Sum(g => g.Count()) + r.Sum(g => g.Count()) + s.Sum(g => g.Count()) + h.Sum(g => g.Count()) > WorkSeriesAsk.MaxRows) return null;
            return [.. asked.Select(t => new SeriesTeamRows(t.Value,
                // Each piece once: the team's own row before one a deleted copy of the team left.
                [.. d[t.Key].OrderByDescending(x => RowOf(x).Own).DistinctBy(KeyOf).OrderBy(x => x.Head.First).Select(x => new SeriesPiece(KeyOf(x)!, x.Head.Ended ? x.Head.EndAt : null))],
                // A run whose deliverable's team has no uid has no key, and no other computer can have it.
                [.. r[t.Key].OrderBy(x => x.Start).Select(x => KeyOf(x) is { } key ? new SeriesRunPiece(key, MemberKeyOf(x)!, x.Start, x.End) : null).OfType<SeriesRunPiece>()],
                [.. s[t.Key].OrderBy(x => x.Start).Select(x => new SeriesPiece(KeyOf(x)!, x.End))],
                [.. h[t.Key].OrderByDescending(x => x.TeamId == t.Key).DistinctBy(KeyOf).OrderBy(x => x.Start).Select(x => new SeriesPiece(KeyOf(x)!, x.End))]))];
        }

        /// <summary>The pieces without the ones named, each list on its own.</summary>
        public (IReadOnlyList<MatchedDeliverable> Matched, IReadOnlyList<DeliverableRunSpan> Agent, IReadOnlyList<ScriptRunSpan> Scripts, IReadOnlyList<HostRunSeriesSpan> Hosts)
            Without(IReadOnlyDictionary<Guid, SeriesExcept> except)
        {
            bool Out(long team, Func<SeriesExcept, HashSet<string>> list, Func<string?> key) =>
                UidOf(team) is { } uid && except.TryGetValue(uid, out var lists) && list(lists) is { Count: > 0 } keys && key() is { } k && keys.Contains(k);
            return ([.. matched.Where(m => !Out(RowOf(m).Team, x => x.Deliverables, () => KeyOf(m)))],
                [.. agent.Where(r => !Out(r.TeamId, x => x.Runs, () => KeyOf(r)))],
                [.. scripts.Where(s => !Out(s.TeamId, x => x.Scripts, () => KeyOf(s)))],
                [.. hosts.Where(h => !Out(TeamOf(h), x => x.Hosts, () => KeyOf(h)))]);
        }
    }
}
