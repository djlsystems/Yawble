using Yawble.Core.Scheduling;
using static Yawble.Core.Bus.BusEngine;
using static Yawble.Core.Bus.BusFacts;
using static Yawble.Core.Bus.DeliverableIdleness;
using static Yawble.Core.Bus.LeaseReads;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// What is read of the teams for a person, the Concierge or a tool: the team list, the run slots, a team's member
/// cards, a team's deliverables and their expiry warnings. Each is computed from a store and the engine's state given
/// (<see cref="EngineView"/>, or the active runs), and decides nothing. The engine asks under its gate with its own
/// store and its state as it is; a screen's read (<see cref="BusScreens"/>) asks with the reader and the view it took.
/// </summary>
/// <param name="options">The bus options: the run limit and the log.</param>
/// <param name="boardOf">The board's service, for a deliverable's time; null when the core has none.</param>
/// <param name="statusLine">A member's status line as it is now; null when it has none.</param>
internal sealed class BusReadModel(BusOptions options, Func<Board.BoardService?> boardOf, Func<long, string?> statusLine)
{
    private readonly BusOptions _options = options;
    private readonly Func<long, string?> _statusLine = statusLine;

    private Board.BoardService? Board => boardOf();

    private void Log(string line) => _options.Log?.Invoke(line);

    internal static TeamsOverview TeamsOverview(BusStore store, EngineView view)
    {
        var queue = store.Queue();
        var members = store.MemberRows();
        var open = store.OpenDecisionsByTeam();
        // A script is a member too (it runs and queues like one), but it is not an agent: it is counted apart.
        var scripts = store.ScriptMemberIds();
        var hostRuns = store.HostRunsNow();
        var keys = store.TeamKeys().ToDictionary(k => k.TeamId);
        var teams = store.Teams().Select(t =>
        {
            var mine = members.Where(m => m.TeamId == t.Id).ToList();
            var ids = mine.Select(m => m.Id).ToHashSet();
            // The member cards' rule: a member with an open needs_decision waits on the person.
            var asking = open.GetValueOrDefault(t.Name)?.Select(m => m.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var waiting = asking is null ? 0 : mine.Count(m => asking.Contains($"{m.Team}/{m.Name}"));
            var scriptCount = ids.Count(scripts.Contains);
            return new TeamSummary(t.Id, t.Name, t.RepoPath, ids.Count - scriptCount,
                // An interactive session holds a run slot, so it counts as running.
                view.Runs.Count(r => ids.Contains(r.Member.Id)) + view.Sessions.Count(ids.Contains),
                queue.Count(q => ids.Contains(q.MemberId)), t.Paused, t.Archived, t.DeliverableExpiryDays ?? DefaultDeliverableExpiryDays, waiting, scriptCount)
            {
                // A program run on this computer for the team is its activity too, when no agent runs.
                HostRunning = hostRuns.Count(r => r.TeamId == t.Id && r.Running),
                HostQueued = hostRuns.Count(r => r.TeamId == t.Id && !r.Running),
                Uid = keys.GetValueOrDefault(t.Id)?.Uid,
                Key = keys.GetValueOrDefault(t.Id)?.Key,
            };
        }).ToArray();
        return new TeamsOverview(teams, open);
    }

    internal RunSlots RunSlots(BusStore store, EngineView view)
    {
        var scripts = view.Runs.Count == 0 ? 0 : view.Runs.Count(r => store.ScriptMemberIds().Contains(r.Member.Id));
        // An interactive session holds a slot as a run does.
        var queued = store.Queue().Count;
        return new RunSlots(view.Runs.Count + view.Sessions.Count, _options.MaxConcurrentAgents(), queued, scripts)
        {
            MemoryWait = queued > 0 ? view.MemoryWait : null,
            KernelMemoryHold = queued > 0 ? view.KernelMemoryHold : null,
        };
    }

    /// <summary>
    /// A team's member cards from what the caller read once (the run queue, the work not started, the paused teams), from
    /// the store and the engine's state given: the bus store and the state now under the gate, or a screen's reader and view.
    /// </summary>
    internal IReadOnlyList<AgentCard> CardsOf(BusStore store, EngineView view, long teamId, IReadOnlyList<BusStore.QueueRow> queue, IReadOnlyList<BusStore.PendingRow> unstarted, IReadOnlySet<long> held)
    {
        var rows = store.MemberRows(teamId);
        var lastRuns = store.LastRuns(teamId);
        // A member with an open needs_decision shows "Waiting on you" (and the decision's id), whatever it said after.
        var asking = rows.Count == 0 ? new Dictionary<string, Message>(StringComparer.OrdinalIgnoreCase) : OpenDecisionByMember(store, rows[0].Team);
        var limitRows = new Lazy<IReadOnlyList<UsageHold>>(() => [.. store.RecentOfType(MessageTypes.Failed, UsageHolds.Window).Select(UsageHolds.FromRow).OfType<UsageHold>()]);
        IReadOnlyList<HostRunNow> hostRuns = rows.Count == 0 ? [] : [.. store.HostRunsNow().Where(r => r.TeamId == teamId)];
        return rows.Select(m =>
        {
            var lease = LeaseOf(m.Id, view.LeaseHolders, view.LeaseQueue);
            var active = view.Runs.FirstOrDefault(r => r.Member.Id == m.Id);
            var position = RunScheduler.PositionOf(queue, q => q.MemberId == m.Id);
            var qualified = $"{m.Team}/{m.Name}";
            var last = lastRuns.GetValueOrDefault(m.Id);
            var decision = asking.GetValueOrDefault(qualified);
            var mine = unstarted.Where(p => string.Equals(p.Subscriber, qualified, StringComparison.OrdinalIgnoreCase)).ToList();
            var (waitState, waitsFor) = mine.Count == 0 ? (null, null) : WaitOf(m.Id, m.TeamId, mine, queue, held, view.Runs);
            var running = active is not null || view.Sessions.Contains(m.Id);
            var limit = last is { State: "failed", FailureClass: FailureClasses.Rate } ? LimitOf(limitRows, qualified) : null;
            return new AgentCard(m,
                // A live interactive session holds a slot: the card shows it running (and Stop ends it).
                // Work not started and not in the run queue says why (waits-for-run, held, pending), as WaitOf does.
                active is not null || view.Sessions.Contains(m.Id) ? "running" : position is not null ? WaitStates.Queued : waitState ?? "idle",
                position, queue.Count,
                mine.Count,
                decision is not null ? WaitingLine(decision) : _statusLine(m.Id),
                active?.RunId,
                active is null ? null : last?.StartedAt,
                last?.State, last?.Reason,
                lease?.State, lease?.What, lease?.Position,
                view.HasSession(m.Id), last?.FailureClass, decision?.Seq, waitState, waitsFor,
                AgentCard.DeliverablesOf(active?.Items))
            {
                // A run of its own going on this computer while the member does not run: it waits on it, it is not idle.
                WaitingOnHostRun = running ? null : HostRunWait.Of(hostRuns, qualified),
                MemoryWait = !running && position is not null ? view.MemoryWait : null,
                KernelMemoryHold = !running && position is not null ? view.KernelMemoryHold : null,
                LimitResumesAt = limit?.Until?.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                LimitResetKnown = limit is null ? null : limit.ResetKnown,
            };
        }).ToArray();
    }

    /// <summary>The member's newest limit row (its hold, active or ended), read once per call; null when it has none.</summary>
    private static UsageHold? LimitOf(Lazy<IReadOnlyList<UsageHold>> rows, string qualified) =>
        rows.Value.LastOrDefault(h => string.Equals(h.Member, qualified, StringComparison.OrdinalIgnoreCase));

    /// <summary>The list, from the store, the active runs and their quiet stretches given: the bus store and the state now under the gate, or a screen's reader and view.</summary>
    /// <remarks><paramref name="retros"/>: false leaves out the Managers' retrospectives (the person's lists hide them).</remarks>
    internal IReadOnlyList<DeliverableSummary> DeliverablesOf(BusStore store, IReadOnlyList<RunContext> runs, Func<RunContext, RunActivitySpans> activityOf,
        string team, int limit, DateTimeOffset now, bool time, bool retros = true) =>
        Listing(store, runs, activityOf, team, limit, now, time, retros).Items;

    /// <summary>When a deliverable ended (an expired one: when the app expired it); null while it is open.</summary>
    internal static DateTimeOffset? EndTimeOf(DeliverableSummary s) => s.State == "open" ? null : s.State == "expired" ? s.ExpiredAt ?? s.EndedAt : s.EndedAt;

    /// <summary>
    /// The list and how many ended ones it leaves out. Without a range: the newest <paramref name="limit"/> and every open one.
    /// With one (from inclusive, to exclusive): every one that ended in it, up to <paramref name="rangeCap"/> (the newest first),
    /// and every open one, however old; the ended ones beyond the cap are counted as left out.
    /// </summary>
    internal DeliverableListing Listing(BusStore store, IReadOnlyList<RunContext> runs, Func<RunContext, RunActivitySpans> activityOf,
        string team, int limit, DateTimeOffset now, bool time, bool retros = true, (DateTimeOffset From, DateTimeOffset To)? range = null, int rangeCap = 1000)
    {
        var teamId = TeamId(store, team);
        var newest = Math.Clamp(limit, 1, 200);
        var all = store.DeliverablesOf(team, -1);
        var retroOf = store.RetroRoots([.. all.Select(w => w.Id)]);
        if (!retros) all = [.. all.Where(w => !retroOf.ContainsKey(w.Id))];
        var pending = store.Pending();
        DeliverableSummary Build((long Id, DateTimeOffset First, DateTimeOffset Last, int Count) w) =>
            Summary(store, runs, activityOf, teamId, team, w, pending, now, time) with { RetroOf = retroOf.TryGetValue(w.Id, out var of) ? of : null };
        if (range is not { } r)
        {
            var shown = all.Where((w, i) => i < newest || !store.DeliverableEnded(w.Id)).Select(Build).ToArray();
            return new DeliverableListing(shown, all.Count - shown.Length);
        }
        // An end is never later than the deliverable's last message: older ones are not read at all.
        var kept = new List<DeliverableSummary>();
        var inRange = 0;
        foreach (var w in all.Where(w => w.Last >= r.From || !store.DeliverableEnded(w.Id)))
        {
            var s = Build(w);
            if (EndTimeOf(s) is { } end && (end < r.From || end >= r.To)) continue;
            if (s.State != "open" && ++inRange > rangeCap) continue;
            kept.Add(s);
        }
        return new DeliverableListing(kept, Math.Max(0, inRange - rangeCap));
    }

    /// <summary>
    /// One deliverable as a team's list shows it, from the store, the active runs and their quiet stretches given: the bus
    /// store and the state now under the gate, or a screen's reader and view.
    /// </summary>
    internal DeliverableSummary Summary(BusStore store, IReadOnlyList<RunContext> runs, Func<RunContext, RunActivitySpans> activityOf, long teamId, string team,
        (long Id, DateTimeOffset First, DateTimeOffset Last, int Count) w, IReadOnlyList<BusStore.PendingRow> pending, DateTimeOffset now, bool time = true)
    {
        var manager = store.TeamMembers(teamId).Single(m => m.Role == MemberRole.Manager);
        var root = store.Find(w.Id);
        var owner = OwnerOf(store, w.Id) ?? manager;
        var thread = store.Deliverable(w.Id);
        var ending = thread.LastOrDefault(m => MessageTypes.DeliverableEnds.Contains(m.Type));
        var ended = store.DeliverableEnded(w.Id);
        var state = !ended || ending is null ? "open" : ending.Type switch
        {
            MessageTypes.DeliverableClosed => "closed",
            MessageTypes.DeliverableExpired => "expired",
            _ => "completed",
        };
        var busy = Busy(owner, w.Id, watcher: null, store.TeamMembers(owner.TeamId), store.Pending(), store, runs);
        if (runs.Any(r => r.Correlation == w.Id && r.Member.Id == owner.Id))
            busy.Insert(0, $"{owner.Name} is running");
        var undeclared = !ended && busy.Count == 0 && store.OpenWakes(w.Id) == 0;
        var idle = ended ? null : IdleOf(store, runs, teamId, w.Id, thread, pending, now);
        DateTimeOffset? endedAt = null, expiredAt = null;
        if (ended && ending is not null)
        {
            endedAt = state == "expired" ? Time(ending, "endedAt") ?? ending.OccurredAt : ending.OccurredAt;
            expiredAt = state == "expired" ? Time(ending, "expiredAt") ?? ending.OccurredAt : null;
        }
        var endingText = ending is null || !ended ? null : ending.Type switch
        {
            MessageTypes.DeliverableClosed => Text(ending, "reason"),
            MessageTypes.DeliverableExpired => Text(ending, "detail") ?? Text(ending, "reason"),
            _ => Text(ending, "delivered"),
        };
        return new DeliverableSummary(w.Id, TitleOf(root), owner.Name, state, undeclared, busy, endingText, w.First, w.Last, w.Count,
            endedAt, expiredAt, idle?.ExpiresAt,
            idle is { Warned: true, Question: { } q } ? WarningText(w.Id, q.Seq) : null,
            ended ? null : (idle?.Question ?? OpenQuestion(thread))?.Seq,
            time ? TimeOf(w.Id, thread, now, () => LiveActivity(now, store, runs, activityOf)) : null,
            WaitingOnYou: !ended && DeliverableStallRules.WaitsOnPerson(thread));
    }

    /// <summary>The deliverable's time from the board (null without one, or when it cannot be read: the list still answers).</summary>
    private Board.TimeSummary? TimeOf(long deliverable, IReadOnlyList<Message> thread, DateTimeOffset now, Func<IReadOnlyList<LiveRunActivity>> live)
    {
        if (Board is not { } board) return null;
        try { return board.Timeline.OfDeliverable(deliverable, thread, live(), now)?.Time; }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or FormatException or ArgumentException)
        {
            Log($"deliverable {deliverable}: its time could not be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>The warnings, from the store and the active runs given: the bus store and the runs now under the gate, or a screen's reader and view.</summary>
    internal static IReadOnlyDictionary<long, DeliverableExpiryWarning> ExpiryWarnings(BusStore store, IReadOnlyList<RunContext> runs, string team)
    {
        var teamId = TeamId(store, team);
        var now = store.Clock.GetUtcNow();
        var pending = store.Pending();
        var result = new Dictionary<long, DeliverableExpiryWarning>();
        foreach (var w in store.OpenDecisions(team).Select(d => d.CorrelationId).Distinct())
        {
            if (store.DeliverableEnded(w)) continue;
            if (IdleOf(store, runs, teamId, w, store.Deliverable(w), pending, now) is { Warned: true, Question: { } q } idle)
                result[w] = new DeliverableExpiryWarning(teamId, team, w, q.Seq, idle.ExpiresAt, WarningText(w, q.Seq));
        }
        return result;
    }
}
