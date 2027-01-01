namespace Yawble.Core.Bus;

/// <summary>
/// Facts of the bus read from a store and the active runs given: a team's id, a deliverable's owner, what still works
/// a deliverable, why undelivered work has not started, the members' open questions. The engine asks them under its
/// gate with its own store and the runs as they are; a screen's read asks them with its reader and its view's runs.
/// Nothing here keeps or changes state.
/// </summary>
internal static class BusFacts
{
    /// <summary>
    /// The id of the team of this name, from the store given (a screen's read gives its reader). One row read; a name the
    /// database's own comparison does not match (it folds the case of ASCII letters only) is looked for among the members' teams.
    /// </summary>
    internal static long TeamId(BusStore store, string team) =>
        store.TeamIdOf(team)
        ?? TeamNames.Find(store.AllMembers(), m => m.Team, team)?.TeamId
        ?? throw new BusRefusal("no_such_team", TeamNames.NotFound(team, store.Teams().Select(t => t.Name)));

    /// <summary>The member a deliverable's root instruction addressed (its owner), from the store given; null when none was.</summary>
    internal static MemberRef? OwnerOf(BusStore store, long correlation)
    {
        var root = store.Find(correlation);
        if (root is null || !root.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)) return null;
        return store.MemberBySubscriber(root.Type[MessageTypes.InstructionPrefix.Length..]);
    }

    /// <summary>
    /// What still works a deliverable (one sentence each), with the team's members and the pending deliveries already read,
    /// from the store and the active runs given (a screen's read gives its reader and its view's runs).
    /// </summary>
    internal static List<string> Busy(MemberRef declarer, long correlation, MemberRef? watcher, IReadOnlyList<MemberRef> teamMembers,
        IReadOnlyList<BusStore.PendingRow> pending, BusStore store, IEnumerable<RunContext> runs)
    {
        var busy = new List<string>();
        foreach (var run in runs)
        {
            if (run.Member.TeamId != declarer.TeamId || run.Member.Id == declarer.Id || run.Correlation != correlation) continue;
            if (watcher is not null && run.Member.Id == watcher.Id && Watching(run.Items[0], declarer.TeamId, correlation, watcher, store)) continue;
            busy.Add($"{run.Member.Name} is running");
        }
        var team = teamMembers.ToDictionary(m => m.Qualified, StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in pending)
        {
            if (row.Correlation != correlation || !team.TryGetValue(row.Subscriber, out var holder)) continue;
            if (holder.Id == declarer.Id && row.Started) continue;
            if (watcher is not null && holder.Id == watcher.Id && store.Find(row.Seq) is { } m && Watching(m, declarer.TeamId, correlation, watcher, store)) continue;
            counts[holder.Name] = counts.GetValueOrDefault(holder.Name) + 1;
        }
        busy.AddRange(counts.Select(kv => $"{kv.Key} has {kv.Value} pending deliver{(kv.Value == 1 ? "y" : "ies")} in this deliverable"));
        return busy;
    }

    /// <summary>A report row a watching Manager holds about another member's work: it never blocks the owner.</summary>
    internal static bool Watching(Message row, long teamId, long correlation, MemberRef watcher, BusStore store) =>
        row.CorrelationId == correlation
        && !row.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)
        && store.MemberBySubscriber(row.Source) is { } source && source.TeamId == teamId && source.Id != watcher.Id;

    /// <summary>
    /// The run a hand-back delivery waits for among the active runs given: the run that sent it. Null when the row is no
    /// hand-back or none of the runs sent it. The hand-back's payload names its run (runId); one without it waits for the
    /// sender's active run of the same causation.
    /// </summary>
    internal static RunContext? HeldBy(BusStore.PendingRow row, IEnumerable<RunContext> runs)
    {
        if (row.Type != MessageTypes.Handback) return null;
        if (row.HandbackRun is { } runId) return runs.FirstOrDefault(c => c.RunId == runId);
        return runs.FirstOrDefault(c =>
            c.Causation == row.Causation && string.Equals(c.Member.Qualified, row.Source, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Why a member's undelivered work (<paramref name="rows"/>: its pending deliveries, in one deliverable or all) has
    /// not started. Its team paused or archived: held. Every unstarted row a hand-back still held for the run that sent it:
    /// waits-for-run, with that sender's name. In the run queue: queued (the only wait for a run slot). Else pending.
    /// <paramref name="runs"/>: the active runs.
    /// </summary>
    internal static (string State, string? WaitsFor) WaitOf(long memberId, long teamId, IReadOnlyList<BusStore.PendingRow> rows,
        IReadOnlyList<BusStore.QueueRow> queue, IReadOnlySet<long> held, IEnumerable<RunContext> runs)
    {
        if (held.Contains(teamId)) return (WaitStates.Held, null);
        var senders = rows.Where(r => !r.Started).Select(r => HeldBy(r, runs)).ToList();
        if (senders.Count > 0 && senders.All(s => s is not null)) return (WaitStates.WaitsForRun, senders[0]!.Member.Name);
        if (queue.Any(q => q.MemberId == memberId && q.Kind == QueueKinds.Run)) return (WaitStates.Queued, null);
        return (WaitStates.Pending, null);
    }

    /// <summary>
    /// Each member's newest unanswered needs_decision in a team, by qualified name (BusStore.OpenDecisions: in any of
    /// its deliverables that has not ended; a question left in an ended one is old and shows nothing here). The status line is the member's last report in memory, so a deliverable_complete or a hand-back after
    /// the question (another deliverable, or the Manager declaring) would replace "needs decision" while the person still
    /// owes the answer; the open question wins until it is answered.
    /// </summary>
    internal static Dictionary<string, Message> OpenDecisionByMember(BusStore store, string team) =>
        store.OpenDecisions(team).GroupBy(m => m.Source, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(m => m.Seq)!, StringComparer.OrdinalIgnoreCase);

    /// <summary>"Waiting on you: " and the decision's summary (or its question).</summary>
    internal static string WaitingLine(Message decision) => BusEngine.WaitingOnYou + ": " + DecisionAsk.Read(decision.Payload).Headline;

    /// <summary>
    /// Every active run of <paramref name="runs"/>, with its lease waits from the lease's own queue (not only a run with an
    /// idle clock). And every member in the run queue, once per deliverable of its ripe undelivered work, since it joined.
    /// </summary>
    internal static IReadOnlyList<LiveRunActivity> LiveActivity(DateTimeOffset now, BusStore store, IReadOnlyList<RunContext> runs, Func<RunContext, RunActivitySpans> activityOf)
    {
        List<LiveRunActivity> live = [.. runs.Select(r => (Context: r, Spans: activityOf(r)))
            .Where(x => x.Spans.Stalls.Count > 0 || x.Spans.Holds.Count > 0)
            .Select(x => new LiveRunActivity(x.Context.Member.Team, x.Context.Member.Name, x.Context.Correlation, x.Spans))];
        var queue = store.Queue().Where(q => q.Kind == QueueKinds.Run).ToList();
        if (queue.Count == 0) return live;
        var unstarted = store.Pending(started: false);
        foreach (var q in queue)
        {
            if (store.Member(q.MemberId) is not { } m) continue;
            var since = Yawble.Core.Board.BoardStore.Time(q.EnqueuedAt);
            foreach (var w in unstarted.Where(p => string.Equals(p.Subscriber, m.Qualified, StringComparison.OrdinalIgnoreCase) && HeldBy(p, runs) is null)
                         .Select(p => p.Correlation).Distinct())
                live.Add(new LiveRunActivity(m.Team, m.Name, w, RunActivitySpans.None, since));
        }
        return live;
    }

    /// <summary>
    /// The deliverables of teams (of <paramref name="teamId"/> only, or just <paramref name="only"/>) and whose: the root's
    /// addressee's team, else the team of its first member's message. A deliverable of no team is left out.
    /// </summary>
    internal static List<(DeliverableHead Head, TeamRow Team, MemberRef? Owner)> HeadsOfTeams(IReadOnlyList<DeliverableHead> all,
        IReadOnlyDictionary<long, TeamRow> teamById, IReadOnlyDictionary<string, TeamRow> teamByName,
        IReadOnlyDictionary<string, MemberRef> byQualified, long? teamId, long? only)
    {
        long? TeamOfQualified(string? qualified)
        {
            if (qualified is null) return null;
            if (byQualified.TryGetValue(qualified, out var m)) return m.TeamId;
            var slash = qualified.IndexOf('/');
            return slash > 0 && teamByName.TryGetValue(qualified[..slash], out var t) ? t.Id : null;
        }
        var heads = new List<(DeliverableHead Head, TeamRow Team, MemberRef? Owner)>();
        foreach (var h in all)
        {
            if (only is { } o && h.Id != o) continue;
            var addressee = h.Root is { } root && root.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)
                ? root.Type[MessageTypes.InstructionPrefix.Length..] : null;
            var owner = addressee is not null && byQualified.TryGetValue(addressee, out var a) ? a : null;
            var team = owner?.TeamId ?? TeamOfQualified(h.FirstMemberSource) ?? TeamOfQualified(addressee);
            if (team is not { } id || !teamById.TryGetValue(id, out var row)) continue;
            if (teamId is { } want && id != want) continue;
            heads.Add((h, row, owner));
        }
        return heads;
    }

    /// <summary>
    /// The deliverables among these that a deleted copy of a team left and the team brought back, each with the row that came back
    /// (<see cref="DeliverableKeys.Replaced"/>). The teams' uids are read only when a deleted team left one of them.
    /// </summary>
    internal static IReadOnlyDictionary<long, long> ReplacedOf(BusStore store, IReadOnlyList<(DeliverableHead Head, TeamRow Team, MemberRef? Owner)> heads,
        IReadOnlyDictionary<long, TeamRow> teamById)
    {
        if (!heads.Any(h => h.Head is { RowTeam: { } t, Number: not null } && !teamById.ContainsKey(t))) return new Dictionary<long, long>();
        var uids = store.TeamKeys().Where(t => t.Uid.Length > 0).ToDictionary(t => t.TeamId, t => Guid.Parse(t.Uid));
        return new DeliverableKeys(uids, heads.Select(h => h.Head)).Replaced([.. heads.Select(h => (h.Head, h.Team.Id))]);
    }
}
