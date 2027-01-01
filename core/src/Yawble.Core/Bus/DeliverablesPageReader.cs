using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Yawble.Core.Bus.BusEngine;
using static Yawble.Core.Bus.BusFacts;
using static Yawble.Core.Bus.DeliverableIdleness;
using static Yawble.Core.Bus.DeliverableStatuses;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>The backlog item a deliverable was dispatched as. <paramref name="Spec"/>: its body (deliverables.get only).</summary>
public sealed record DeliverableItemRef(long Id, string Label, string Title, bool Archived, string Spec);

/// <summary>
/// A member working a deliverable now: running (its run is active), lease (its run waits for the heavy-work lease), or one of
/// <see cref="WaitStates"/> for work not started yet. <paramref name="WaitsFor"/>: with waits-for-run, the name of the member
/// whose run must end first (the hand-back's sender); null otherwise. <paramref name="MemoryWait"/>: with queued, the queue
/// waits for memory rather than a run slot; null otherwise. <paramref name="KernelMemoryHold"/>: with queued, the kernel memory
/// watchdog holds every start; null otherwise.
/// </summary>
public sealed record DeliverableWorker(long Id, string Name, string State, string? WaitsFor = null, Scheduling.MemoryWait? MemoryWait = null,
    Ops.KernelMemoryHold? KernelMemoryHold = null);

/// <summary>
/// Why a member's undelivered work has not started (the Deliverables page's members, team status, the timeline).
/// Only <see cref="Queued"/> is a wait for a run slot.
/// </summary>
public static class WaitStates
{
    /// <summary>queued: the member is in the run queue, waiting for a run slot.</summary>
    public const string Queued = "queued";

    /// <summary>waits-for-run: a hand-back held until the run that sent it ends (and its branch is fetched back).</summary>
    public const string WaitsForRun = "waits-for-run";

    /// <summary>held: the member's team is paused or archived.</summary>
    public const string Held = "held";

    /// <summary>pending: anything else (the member runs in another deliverable, has a session open, waits to retry a start, ...).</summary>
    public const string Pending = "pending";

    public static readonly IReadOnlyList<string> All = [Queued, WaitsForRun, Held, Pending];

    /// <summary>The state in words (the companion's and the Deliverables page's wording).</summary>
    public static string Text(string state, string? waitsFor) => state switch
    {
        Queued => "queued for a run slot",
        WaitsForRun => $"waits for {waitsFor ?? "the sender"}'s run to end",
        Held => "waits: team paused",
        _ => "has work waiting",
    };
}

/// <summary>
/// One row of the Deliverables page: the team's DeliverableSummary with its clean title, plus
/// its team, the Status column's word, who works it now and the backlog item it came from.
/// </summary>
public sealed record DeliverableRow(DeliverableSummary Summary, string Team, long TeamId, long? OwnerId, string Status, string? WaitingFor,
    bool Working, DeliverableItemRef? Item, IReadOnlyList<DeliverableWorker> Members)
{
    /// <summary>With waitingFor slot: the queue waits for memory rather than a run slot; null otherwise.</summary>
    public Scheduling.MemoryWait? MemoryWait => WaitingFor == "slot" ? Members.FirstOrDefault(m => m.State == WaitStates.Queued)?.MemoryWait : null;

    /// <summary>With waitingFor slot: the kernel memory watchdog holds every start; null otherwise.</summary>
    public Ops.KernelMemoryHold? KernelMemoryHold => WaitingFor == "slot" ? Members.FirstOrDefault(m => m.State == WaitStates.Queued)?.KernelMemoryHold : null;
}

/// <summary>deliverables.list's answer: the rows, the chips' counts (team and text filters only), whether rows were cut, and the core's now.</summary>
public sealed record DeliverablesPage(IReadOnlyList<DeliverableRow> Rows, IReadOnlyDictionary<string, int> Counts, bool Truncated, DateTimeOffset Now);

/// <summary>The Status column's words.</summary>
public static class DeliverableStatuses
{
    public const string Running = "running", NeedsYou = "needs-you", Waiting = "waiting", Idle = "idle", Stopped = "stopped",
        Completed = "completed", Closed = "closed", Expired = "expired";

    public static readonly IReadOnlyList<string> All = [Running, NeedsYou, Waiting, Idle, Stopped, Completed, Closed, Expired];

    /// <summary>The state filter's chips: open, needs-you, done, closed (closed and expired), all; or one status.</summary>
    public static bool StateFilterMatches(string? filter, string status)
    {
        var f = (filter ?? "all").Trim().ToLowerInvariant();
        return f switch
        {
            "" or "all" => true,
            "open" => status is DeliverableStatuses.Running or DeliverableStatuses.NeedsYou or DeliverableStatuses.Waiting or DeliverableStatuses.Idle or DeliverableStatuses.Stopped,
            "done" => status == DeliverableStatuses.Completed,
            "closed" => status is DeliverableStatuses.Closed or DeliverableStatuses.Expired,
            _ when DeliverableStatuses.All.Contains(f) => status == f,
            _ => throw new BusRefusal("bad_params", $"state must be all, open, needs-you, done, closed or one of {string.Join(", ", DeliverableStatuses.All)}"),
        };
    }
}

/// <summary>
/// The Deliverables page: every team's deliverables in one list. Read in a fixed number of statements however many
/// deliverables there are (the heads of all of them in one, then the threads, wakes, expiry rows, items and times of the
/// ones shown in one each): no per-deliverable query.
/// It is computed from one read of the database and the engine's state as a view, and touches nothing of the engine.
/// </summary>
/// <param name="options">The bus options: the log.</param>
/// <param name="boardOf">The board's service, for the backlog items and the times; null when the core has none.</param>
internal sealed class DeliverablesPageReader(BusOptions options, Func<Board.BoardService?> boardOf)
{
    private Board.BoardService? Board => boardOf();

    private void Log(string line) => options.Log?.Invoke(line);

    private sealed record Candidate(DeliverableHead Head, TeamRow Team, MemberRef? Owner, DeliverableItemRef? Item, string Title)
    {
        public List<DeliverableWorker> Members { get; } = [];
        public string Status { get; set; } = DeliverableStatuses.Idle;
        public string? WaitingFor { get; set; }
        public bool Working { get; set; }
        public IdleDeliverable? Idle { get; set; }
        public Message? Question { get; set; }
    }

    /// <summary>
    /// The page from one read of the database (<paramref name="store"/>) and the engine's state in <paramref name="view"/>.
    /// It touches nothing else of the engine, so it runs without the gate.
    /// </summary>
    /// <remarks><paramref name="retros"/>: false leaves out the Managers' retrospectives, from the rows and the counts; counts["retros"] says how many.
    /// <paramref name="zone"/>: counts["completedToday"] is the completed ones whose end falls in today's local day there
    /// (as stats.workSeries' Day bucket counts them); null: this computer's zone.</remarks>
    internal DeliverablesPage ReadPage(BusStore store, EngineView view, long? teamId, string? q, string? state, int limit, long? only, Func<long, bool>? include, bool retros = true,
        TimeZoneInfo? zone = null)
    {
        var read = Match(store, view, teamId, q, state, only, include, retros, zone);
        var (now, byTeam, pending, threads, wakes, counts, matching, retroOf) =
            (read.Now, read.ByTeam, read.Pending, read.Threads, read.Wakes, read.Counts, read.Matching, read.RetroOf);
        var shown = matching.Where((c, i) => i < limit || !c.Head.Ended).ToList();

        // 6. The rows: the ended ones' threads, everyone's time, and the summaries.
        var missing = shown.Where(c => !threads.ContainsKey(c.Head.Id)).Select(c => c.Head.Id).ToList();
        foreach (var (k, v) in store.Threads(missing)) threads[k] = v;
        var shownThreads = shown.ToDictionary(c => c.Head.Id, c => threads.GetValueOrDefault(c.Head.Id) ?? []);
        var times = TimesOf(store, view, shownThreads, now);
        var rows = new List<DeliverableRow>();
        foreach (var c in shown)
        {
            var manager = byTeam.GetValueOrDefault(c.Team.Id)?.FirstOrDefault(m => m.Role == MemberRole.Manager);
            var owner = c.Owner ?? manager;
            var summary = PageSummary(store, view, c, owner, shownThreads[c.Head.Id], byTeam.GetValueOrDefault(c.Team.Id) ?? [], pending,
                wakes.GetValueOrDefault(c.Head.Id), times.GetValueOrDefault(c.Head.Id));
            if (retroOf.TryGetValue(c.Head.Id, out var looksBack)) summary = summary with { RetroOf = looksBack };
            rows.Add(new DeliverableRow(summary, c.Team.Name, c.Team.Id, owner?.Id, c.Status, c.WaitingFor, c.Working, c.Item,
                [.. c.Members.OrderBy(m => m.State switch { "running" => 0, "lease" => 1, _ => 2 }).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)]));
        }
        return new DeliverablesPage(rows, counts, shown.Count < matching.Count, now);
    }

    /// <summary>
    /// Every deliverable the page's filters keep (the same filters, in the same order, as <see cref="ReadPage"/>), without
    /// the page's row cap and without its rows' summaries: stats.workSeries counts exactly what the list shows.
    /// </summary>
    /// <returns>Replaced: the rows a deleted copy of a team left that the page leaves out, each with the row that came back (<see cref="DeliverableKeys.Replaced"/>).</returns>
    internal (IReadOnlyList<MatchedDeliverable> Matched, IReadOnlyDictionary<long, long> Replaced) MatchAll(BusStore store, EngineView view, long? teamId, string? q, string? state,
        Func<long, bool>? include, bool retros)
    {
        var read = Match(store, view, teamId, q, state, only: null, include, retros);
        return ([.. read.Matching.Select(c => new MatchedDeliverable(c.Head, c.Team.Id, c.Status))], read.Replaced);
    }

    private sealed record Matched(DateTimeOffset Now, Dictionary<long, IReadOnlyList<MemberRef>> ByTeam, IReadOnlyList<BusStore.PendingRow> Pending,
        Dictionary<long, IReadOnlyList<Message>> Threads, IReadOnlyDictionary<long, int> Wakes, Dictionary<string, int> Counts, List<Candidate> Matching,
        Dictionary<long, long> RetroOf, IReadOnlyDictionary<long, long> Replaced);

    /// <summary>Steps 1 to 5 of the page: which deliverables, their filters, statuses and the chips' counts.</summary>
    /// <remarks><paramref name="zone"/>: the zone whose local day counts["completedToday"] counts (null: this computer's).</remarks>
    private Matched Match(BusStore store, EngineView view, long? teamId, string? q, string? state, long? only, Func<long, bool>? include, bool retros,
        TimeZoneInfo? zone = null)
    {
        var now = store.Clock.GetUtcNow();
        var teams = store.Teams();
        if (teamId is { } tid && teams.All(t => t.Id != tid)) throw new BusRefusal("no_such_team", $"there is no team {tid}");
        var teamById = teams.ToDictionary(t => t.Id);
        var teamByName = teams.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var members = store.AllMembers();
        var byQualified = members.GroupBy(m => m.Qualified, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byTeam = members.GroupBy(m => m.TeamId).ToDictionary(g => g.Key, g => (IReadOnlyList<MemberRef>)[.. g]);

        // 1. Which deliverables, and whose (HeadsOfTeams), and the goal filter.
        var heads = HeadsOfTeams(store.DeliverableHeads(), teamById, teamByName, byQualified, teamId, only);
        if (include is not null) heads = heads.Where(h => include(h.Head.Id)).ToList();
        // A team that moved away and came back has its deliverables twice: the ones its deleted copy left are not shown or counted.
        // Before the other filters: which of the two rows is the one that counts does not depend on them.
        IReadOnlyDictionary<long, long> replaced = new Dictionary<long, long>();
        if (heads.Any(h => h.Head is { RowTeam: { } t, Number: not null } && !teamById.ContainsKey(t)))
        {
            var uids = store.TeamKeys().Where(t => t.Uid.Length > 0).ToDictionary(t => t.TeamId, t => Guid.Parse(t.Uid));
            replaced = new DeliverableKeys(uids, heads.Select(h => h.Head)).Replaced([.. heads.Select(h => (h.Head, h.Team.Id))]);
            heads = heads.Where(h => !replaced.ContainsKey(h.Head.Id)).ToList();
        }
        var retroOf = new Dictionary<long, long>();
        foreach (var (h, _, _) in heads)
            if (h.Root is { } root && BusStore.RetroOf(root) is { } of) retroOf[h.Id] = of;

        // 2. The backlog item each came from (its dispatch, else the root's payload item) and so its clean title.
        var items = ItemsOf(heads.Select(h => h.Head).ToList());
        var pending = store.Pending();
        var leaseWaiting = view.LeaseQueue.Select(l => l.Run.RunId).ToHashSet();
        var queue = store.Queue();
        var held = store.HeldTeams();
        var candidates = new List<Candidate>();
        foreach (var (h, team, owner) in heads)
        {
            var item = items.GetValueOrDefault(h.Id);
            var c = new Candidate(h, team, owner, item, item?.Title is { Length: > 0 } t ? Clip(t) : TitleOf(h.Root));
            if (!h.Ended) c.Members.AddRange(WorkersOf(view.Runs, h.Id, pending, leaseWaiting, byQualified, queue, held, view.MemoryWait, view.KernelMemoryHold));
            candidates.Add(c);
        }

        // 3. The text filter: every word in the id, title, item, team, owner or a member working it.
        var words = (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0)
            candidates = candidates.Where(c => words.All(w => Haystack(c, byTeam).Any(s => s.Contains(w, StringComparison.OrdinalIgnoreCase)))).ToList();

        // The retrospectives the filters matched: left out unless asked for, and counted either way.
        var retroCount = candidates.Count(c => retroOf.ContainsKey(c.Head.Id));
        if (!retros) candidates = candidates.Where(c => !retroOf.ContainsKey(c.Head.Id)).ToList();

        // 4. Each one's status: an ended one by its end; an open one from its thread and what works it now.
        var open = candidates.Where(c => !c.Head.Ended).Select(c => c.Head.Id).ToList();
        var threads = new Dictionary<long, IReadOnlyList<Message>>(store.Threads(open));
        var wakes = store.OpenWakesOf(open);
        var expiries = store.DeliverableExpiries(open);
        foreach (var c in candidates)
        {
            if (c.Head.Ended)
            {
                c.Status = c.Head.EndType switch
                {
                    MessageTypes.DeliverableClosed => DeliverableStatuses.Closed,
                    MessageTypes.DeliverableExpired => DeliverableStatuses.Expired,
                    _ => DeliverableStatuses.Completed,
                };
                continue;
            }
            var thread = threads.GetValueOrDefault(c.Head.Id) ?? [];
            var w = c.Head.Id;
            var openWakes = wakes.GetValueOrDefault(w);
            c.Idle = IdleOf(w, thread, pending, now, view.Runs, () => openWakes, () => expiries.GetValueOrDefault(w),
                () => Math.Clamp(teamById[c.Team.Id].DeliverableExpiryDays ?? DefaultDeliverableExpiryDays, MinDeliverableExpiryDays, MaxDeliverableExpiryDays));
            c.Question = c.Idle?.Question ?? OpenQuestion(thread);
            var active = view.Runs.Where(x => x.Correlation == w).ToList();
            c.Working = active.Count > 0;
            (c.Status, c.WaitingFor) =
                c.Question is not null ? (DeliverableStatuses.NeedsYou, null)
                : active.Any(r => !leaseWaiting.Contains(r.RunId)) ? (DeliverableStatuses.Running, null)
                : active.Count > 0 ? (DeliverableStatuses.Waiting, "lease")
                : pending.Any(p => p.Correlation == w) ? (DeliverableStatuses.Waiting, WaitingForOf(c.Members))
                : openWakes > 0 || ResumeDue(thread) ? (DeliverableStatuses.Waiting, "wake")
                : LastRunStopped(thread) ? (DeliverableStatuses.Stopped, null)
                : (DeliverableStatuses.Idle, (string?)null);
        }

        // 5. The chips' counts (before the state filter and the limit), then the state filter and the limit.
        var today = Stats.WorkSeries.DayOf(now, zone ?? TimeZoneInfo.Local);
        var counts = new Dictionary<string, int>
        {
            ["all"] = candidates.Count,
            ["open"] = candidates.Count(c => !c.Head.Ended),
            ["needsYou"] = candidates.Count(c => c.Status == DeliverableStatuses.NeedsYou),
            ["done"] = candidates.Count(c => c.Status == DeliverableStatuses.Completed),
            ["closed"] = candidates.Count(c => c.Status is DeliverableStatuses.Closed or DeliverableStatuses.Expired),
            ["completedToday"] = candidates.Count(c => Stats.WorkSeries.CompletedIn(c.Head, c.Status, today)),
            ["retros"] = retroCount,
        };
        foreach (var s in new[] { DeliverableStatuses.Running, DeliverableStatuses.Waiting, DeliverableStatuses.Idle, DeliverableStatuses.Stopped, DeliverableStatuses.Completed, DeliverableStatuses.Expired })
            counts[s] = candidates.Count(c => c.Status == s);
        var matching = candidates.Where(c => StateFilterMatches(state, c.Status)).ToList(); // heads are newest activity first
        return new Matched(now, byTeam, pending, threads, wakes, counts, matching, retroOf, replaced);
    }

    /// <summary>DeliverableSummary from what <see cref="ReadPage"/> read (as <c>Summary</c> computes it, without a query of its own).</summary>
    private static DeliverableSummary PageSummary(BusStore store, EngineView view, Candidate c, MemberRef? owner, IReadOnlyList<Message> thread, IReadOnlyList<MemberRef> teamMembers,
        IReadOnlyList<BusStore.PendingRow> pending, int openWakes, Board.TimeSummary? time)
    {
        var w = c.Head.Id;
        var ending = thread.LastOrDefault(m => MessageTypes.DeliverableEnds.Contains(m.Type));
        var ended = c.Head.Ended;
        var state = !ended || ending is null ? "open" : ending.Type switch
        {
            MessageTypes.DeliverableClosed => "closed",
            MessageTypes.DeliverableExpired => "expired",
            _ => "completed",
        };
        var busy = owner is null ? [] : Busy(owner, w, watcher: null, teamMembers, pending, store, view.Runs);
        if (owner is not null && view.Runs.Any(r => r.Correlation == w && r.Member.Id == owner.Id))
            busy.Insert(0, $"{owner.Name} is running");
        var undeclared = !ended && busy.Count == 0 && openWakes == 0;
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
        var idle = c.Idle;
        return new DeliverableSummary(w, c.Title, owner?.Name, state, undeclared, busy, endingText, c.Head.First, c.Head.Last, c.Head.Count,
            endedAt, expiredAt, idle?.ExpiresAt,
            idle is { Warned: true, Question: { } q } ? WarningText(w, q.Seq) : null,
            ended ? null : c.Question?.Seq,
            time, WaitingOnYou: !ended && DeliverableStallRules.WaitsOnPerson(thread));
    }

    /// <summary>The times of these deliverables from the board, read together (null each without a board, or when it cannot be read).</summary>
    private IReadOnlyDictionary<long, Board.TimeSummary> TimesOf(BusStore store, EngineView view, IReadOnlyDictionary<long, IReadOnlyList<Message>> threads, DateTimeOffset now)
    {
        if (Board is not { } board || threads.Count == 0) return new Dictionary<long, Board.TimeSummary>();
        try { return board.Timeline.TimesOf(threads, LiveActivity(now, store, view.Runs, r => view.ActivityOf(r, now)), now); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or FormatException or ArgumentException)
        {
            Log($"deliverables page: times could not be read: {ex.Message}");
            return new Dictionary<long, Board.TimeSummary>();
        }
    }

    /// <summary>
    /// Each deliverable's backlog item: its newest dispatch (backlog_dispatches), else the item that points at it, else, when
    /// it began as an item's dispatch, the one item its cards name. The label in the root message is never looked up: an
    /// imported message keeps the number the item had on the other computer, which is another item's here.
    /// </summary>
    private Dictionary<long, DeliverableItemRef> ItemsOf(IReadOnlyList<DeliverableHead> heads)
    {
        var result = new Dictionary<long, DeliverableItemRef>();
        if (Board is not { } board || heads.Count == 0) return result;
        try
        {
            var store = board.Store;
            var dispatched = store.ItemsOfDeliverables(heads.Select(h => h.Id).ToList());
            foreach (var (w, item) in dispatched) result[w] = Ref(item);

            var unrecorded = heads.Where(h => !result.ContainsKey(h.Id) && h.Root is { } r && Text(r, "item") is not null).ToList();
            var named = store.ItemIdsOnCards(unrecorded.Select(h => h.Id).ToList());
            var byId = store.ItemsById(named.Values.Distinct().ToList());
            foreach (var h in unrecorded)
                // An item made after the deliverable began is not the one it began as.
                if (named.TryGetValue(h.Id, out var id) && byId.TryGetValue(id, out var item) && MadeBy(item, h.Root!)) result[h.Id] = Ref(item);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Log($"deliverables page: backlog items could not be read: {ex.Message}");
        }
        return result;

        static DeliverableItemRef Ref(Board.ItemRow i) => new(i.Id, i.Label, i.Title, i.ArchivedAt is not null, i.Body);

        static bool MadeBy(Board.ItemRow item, Message root) =>
            DateTimeOffset.TryParse(item.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var made) && made <= root.OccurredAt;
    }

    /// <summary>
    /// Who works the deliverable now: running (active run), lease (its active run waits for the lease), else why its
    /// delivery here has not started (<see cref="WaitOf"/>: queued, waits-for-run with the sender's name, held, pending).
    /// </summary>
    private static IEnumerable<DeliverableWorker> WorkersOf(IReadOnlyList<RunContext> runs, long deliverable, IReadOnlyList<BusStore.PendingRow> pending, IReadOnlySet<long> leaseWaiting,
        IReadOnlyDictionary<string, MemberRef> byQualified, IReadOnlyList<BusStore.QueueRow> queue, IReadOnlySet<long> held, Scheduling.MemoryWait? memoryWait,
        Ops.KernelMemoryHold? kernelHold)
    {
        var seen = new HashSet<long>();
        foreach (var run in runs.Where(r => r.Correlation == deliverable))
            if (seen.Add(run.Member.Id))
                yield return new DeliverableWorker(run.Member.Id, run.Member.Name, leaseWaiting.Contains(run.RunId) ? "lease" : "running");
        foreach (var g in pending.Where(p => p.Correlation == deliverable).GroupBy(p => p.Subscriber, StringComparer.OrdinalIgnoreCase))
            if (byQualified.TryGetValue(g.Key, out var m) && seen.Add(m.Id))
            {
                var (state, waitsFor) = WaitOf(m.Id, m.TeamId, [.. g], queue, held, runs);
                yield return new DeliverableWorker(m.Id, m.Name, state, waitsFor, state == WaitStates.Queued ? memoryWait : null,
                    state == WaitStates.Queued ? kernelHold : null);
            }
    }

    /// <summary>The row's waitingFor when the deliverable waits on undelivered work: slot only while a member is queued for one.</summary>
    private static string WaitingForOf(IReadOnlyList<DeliverableWorker> workers)
    {
        var states = workers.Select(m => m.State).ToHashSet();
        return states.Contains(WaitStates.Queued) ? "slot"
            : states.Contains(WaitStates.WaitsForRun) ? WaitStates.WaitsForRun
            : states.Contains(WaitStates.Pending) ? WaitStates.Pending
            : states.Contains(WaitStates.Held) ? WaitStates.Held
            : WaitStates.Pending;
    }

    /// <summary>The newest run end in the thread was a run the person stopped (failed with class stopped).</summary>
    private static bool LastRunStopped(IReadOnlyList<Message> thread) =>
        thread.LastOrDefault(m => m.Type is MessageTypes.Completed or MessageTypes.Failed) is { Type: MessageTypes.Failed } f
        && Text(f, "failureClass") == FailureClasses.Stopped;

    private static IEnumerable<string> Haystack(Candidate c, IReadOnlyDictionary<long, IReadOnlyList<MemberRef>> byTeam)
    {
        yield return "#" + c.Head.Id.ToString(CultureInfo.InvariantCulture);
        yield return c.Title;
        yield return c.Team.Name;
        if (c.Item is { } i) { yield return i.Label; yield return i.Title; }
        var owner = c.Owner ?? byTeam.GetValueOrDefault(c.Team.Id)?.FirstOrDefault(m => m.Role == MemberRole.Manager);
        if (owner is not null) yield return owner.Name;
        foreach (var m in c.Members) yield return m.Name;
    }

    private static string Clip(string s)
    {
        var line = s.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? s.Trim();
        return line.Length <= 100 ? line : line[..99] + "…";
    }
}
