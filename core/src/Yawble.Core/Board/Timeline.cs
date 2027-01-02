using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Board;

/// <summary>
/// The board's time categories. Every moment of a card or a deliverable is in exactly one, so they add up to its overall time.
/// For a deliverable, a moment takes the highest category among its open cards (and its card-less runs), in
/// <see cref="ByPriority"/> order.
/// </summary>
public static class TimeCategories
{
    public const string AgentWorking = "agent-working", Stalled = "stalled", WaitingOnYou = "waiting-on-you",
        WaitingForSlot = "waiting-for-slot", WaitingOnTeammate = "waiting-on-teammate", Blocked = "blocked",
        Scheduled = "scheduled", NotStarted = "not-started", Idle = "idle", WasDone = "was-done",
        // A host task run (a program run on this computer) asked in the deliverable is running or queued: the team waits on it.
        WaitingOnHostRun = "waiting-on-host-run";

    /// <summary>Highest first: Agent working > Waiting on you > Stalled > Waiting for a slot > Waiting on a host run > Waiting on a teammate > Blocked > Scheduled > Not started > Idle > Was done.</summary>
    public static readonly IReadOnlyList<string> ByPriority =
        [AgentWorking, WaitingOnYou, Stalled, WaitingForSlot, WaitingOnHostRun, WaitingOnTeammate, Blocked, Scheduled, NotStarted, Idle, WasDone];

    /// <summary>How long an agent run may show no sign of activity before that time is Stalled (the idle watchdog's signal).</summary>
    public static TimeSpan StallThreshold => RunActivitySpans.StallAfter;

    public static int Rank(string category)
    {
        for (var i = 0; i < ByPriority.Count; i++) if (ByPriority[i] == category) return i;
        return ByPriority.Count;
    }

    /// <summary>
    /// A card's category from its stored state: Done is Was done (it counts only if the card is reopened); no member is
    /// Not started; then by status. Whether a run is really working it (Agent working, Stalled, Waiting for a slot) comes
    /// from its runs at read time (<see cref="TimelineCalculator"/>).
    /// </summary>
    public static string OfState(string? member, string status, string lane) =>
        lane == Lanes.Done ? WasDone
        : member is null ? NotStarted
        : status switch
        {
            "queued" => WaitingForSlot,
            "running" => AgentWorking,
            "needs-decision" => WaitingOnYou,
            "blocked" or "failed" => Blocked,
            "handback" or "completed" => WaitingOnTeammate,
            // The person stopped the run; nothing works the card and nothing blocks it until new work.
            Lanes.Stopped => Idle,
            _ => Idle,
        };
}

/// <summary>The moments a timeline marks on its axis.</summary>
public static class TimeMarkers
{
    public const string Planned = "planned", Started = "started", Reopen = "reopen", Handback = "handback",
        DecisionAsked = "decision-asked", DecisionAnswered = "decision-answered", WatchdogEnd = "watchdog-end", Expired = "expired";
}

/// <summary>One category's share of an overall time.</summary>
public sealed record TimeShare(string Category, long Ms);

/// <summary>
/// The wire contract's <c>time</c> on a BoardCard and on a deliverable item. <see cref="EndedHow"/>: done (a card),
/// completed, closed, stopped or expired; null while open. The breakdown's ms add up to <see cref="OverallMs"/> exactly.
/// </summary>
public sealed record TimeSummary(
    string CreatedAt, string? StartedAt, string? EndedAt, string? EndedHow, bool Open, long OverallMs, bool Rebuilt,
    IReadOnlyList<TimeShare> Breakdown, WaitedOn? MostWaitedOn = null, HostRunWaited? HostRunWait = null,
    WaitedForYou? WaitedForYou = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["createdAt"] = CreatedAt, ["startedAt"] = StartedAt, ["endedAt"] = EndedAt, ["endedHow"] = EndedHow,
            ["open"] = Open, ["overallMs"] = OverallMs, ["rebuilt"] = Rebuilt,
            ["breakdown"] = new JsonArray([.. Breakdown.Select(b => (JsonNode)new JsonObject { ["category"] = b.Category, ["ms"] = b.Ms })]),
        };
        // Absent when nothing waited on a teammate.
        if (MostWaitedOn is { } w) o["mostWaitedOn"] = new JsonObject { ["member"] = w.Member, ["ms"] = w.Ms };
        // Absent when nothing waited on a host run.
        if (HostRunWait is { } h) o["hostRunWait"] = new JsonObject { ["runId"] = h.RunId, ["task"] = h.Task, ["ms"] = h.Ms, ["text"] = h.Text };
        // Absent when nothing was ever asked of the person, and on a card.
        if (WaitedForYou is { } y) o["waitedForYou"] = new JsonObject { ["ms"] = y.Ms, ["stoodStillMs"] = y.StoodStillMs };
        return o;
    }
}

/// <summary>The host task run a deliverable waited on longest: of its Waiting on a host run time, how long on this run.</summary>
public sealed record HostRunWaited(long RunId, string Task, long Ms)
{
    /// <summary>"waiting on host run 59 (test-ref)": the time split's line.</summary>
    public string Text => $"waiting on host run {RunId} ({Task})";
}

/// <summary>A host task run asked in a deliverable: from its start (or queueing) to its end, or still going (null).</summary>
public sealed record HostRunSpan(long RunId, string Task, DateTimeOffset Start, DateTimeOffset? End);

/// <summary>
/// The member a deliverable waited on most: of its Waiting on a teammate time, how long it waited on this member's
/// run or hand-back (the member of the card that waited).
/// </summary>
public sealed record WaitedOn(string Member, long Ms)
{
    /// <summary>"Most waited on: TesterAmy (2 h 10 m)": the time split's and the digest's words.</summary>
    public string Text => $"Most waited on: {Member} ({Span(Ms)})";

    /// <summary>"2 h 10 m", "5 m 30 s", "45 s".</summary>
    public static string Span(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        var h = (long)t.TotalHours;
        return h > 0 ? $"{h} h {t.Minutes} m" : t.Minutes > 0 ? $"{t.Minutes} m {t.Seconds} s" : $"{t.Seconds} s";
    }
}

/// <summary>A stretch of one category. <see cref="On"/>: for Waiting on a teammate on a card, the member waited on (null otherwise).</summary>
public sealed record TimeBand(string Category, DateTimeOffset Start, DateTimeOffset End, string? On = null);

/// <summary>A moment on the axis; <see cref="Card"/> says whose, on a deliverable's timeline.</summary>
public sealed record TimeMarker(string Kind, DateTimeOffset At, long? Card = null);

/// <summary>
/// A card's stored state from <see cref="At"/> on. A Scheduled state lasts until <see cref="Until"/> (the wake it asked
/// for); after that the card is Done again when <see cref="Done"/>, else Idle.
/// </summary>
public sealed record TimelineState(DateTimeOffset At, string Category, bool Done, string? Member = null, DateTimeOffset? Until = null);

/// <summary>One agent run: queued, then started, then ended (null while it runs).</summary>
public sealed record RunSpan(string Member, DateTimeOffset Queued, DateTimeOffset Started, DateTimeOffset? Ended);

/// <summary>What a card's timeline is computed from.</summary>
public sealed record CardTimelineInput(
    long Id, string? Member, string Title, DateTimeOffset Created, DateTimeOffset? Started, string? EndedHow, DateTimeOffset? EndedAt, bool Rebuilt,
    IReadOnlyList<TimelineState> States, IReadOnlyList<ActivitySpan> Stalls, IReadOnlyList<ActivitySpan> Holds, IReadOnlyList<RunSpan> Runs,
    IReadOnlyList<TimeMarker> Markers);

/// <summary>
/// A card's timeline: its time, its bands from created to its end (or now), and its markers. <see cref="Live"/>: the
/// stretches it was not in Done, created to now, which a deliverable merges.
/// </summary>
public sealed record CardTimeline(long Id, string? Member, string Title, TimeSummary Time, IReadOnlyList<TimeBand> Bands,
    IReadOnlyList<TimeMarker> Markers, IReadOnlyList<TimeBand> Live);

/// <summary>
/// A member's work in a deliverable that is on none of its cards (the Manager's own runs, its questions).
/// <see cref="PutBack"/>: its work put back on its queue to wait for the heavy-work lease, until its next run started.
/// </summary>
public sealed record LooseInput(string Member, IReadOnlyList<RunSpan> Runs, IReadOnlyList<ActivitySpan> Stalls, IReadOnlyList<ActivitySpan> Holds,
    IReadOnlyList<ActivitySpan> Asks, IReadOnlyList<ActivitySpan> Wakes, IReadOnlyList<TimeMarker> Markers, IReadOnlyList<ActivitySpan>? PutBack = null);

/// <summary>One end of a deliverable: when (an expired one's last activity), how, and when new work reopened it (null: it still is ended).</summary>
public sealed record DeliverableEnd(DateTimeOffset EndAt, string How, DateTimeOffset? ReopenAt = null, DateTimeOffset? ExpiredAt = null);

/// <param name="HostRuns">The host task runs its members asked in it (null: none): their span is Waiting on a host run.</param>
/// <param name="Asked">When something asked of the person was open in it (null: nothing was): see <see cref="TimelineCalculator.Deliverable"/>.</param>
public sealed record DeliverableTimelineInput(long Id, DateTimeOffset Created, IReadOnlyList<DeliverableEnd> Ends, IReadOnlyList<CardTimeline> Cards, IReadOnlyList<LooseInput> Loose,
    IReadOnlyList<HostRunSpan>? HostRuns = null, IReadOnlyList<ActivitySpan>? Asked = null);

/// <summary>A row of a deliverable's timeline: a card (with its member and title), or a member's card-less work.</summary>
public sealed record TimelineRow(long? Card, string? Member, string? Title, IReadOnlyList<TimeBand> Bands);

public sealed record DeliverableTimeline(long Id, TimeSummary Time, IReadOnlyList<TimelineRow> Rows, IReadOnlyList<TimeBand> Summary, IReadOnlyList<TimeMarker> Markers);

/// <summary>
/// Computes the board's times. Pure: every input, "now" included, is given, so tests use fixed times only.
/// <list type="bullet">
/// <item>A card: created (planned) to the last time it entered Done, or now while it is not in Done. Its stored states
///   give the category; while a run of its member is active the time is Agent working, except the run's stalls (Stalled)
///   and its waits for the heavy-work lease (Waiting for a slot); a run in the run queue (queued to started, or still
///   queued now: a live queue entry) is Waiting for a slot. A card with work for its member that is not in the run queue
///   (busy elsewhere, team held, a hand-back waiting for its sender's run) is Waiting on a teammate. Time in Done
///   before a reopen is Was done.</item>
/// <item>A deliverable: created (its first message) to its last end (completed, closed, expired: an expired one's last
///   activity), or now while open. Each moment takes the highest category of its cards not in Done and of its card-less
///   runs; nothing at all is Idle; time between an end and the work that reopened it is Was done. While something asked
///   of the person is open, a moment that would be Waiting on a teammate or lower is Waiting on you.</item>
/// </list>
/// </summary>
public static class TimelineCalculator
{
    private readonly record struct Seg(string Category, bool Done, long Start, long End, string? On = null);

    public static CardTimeline Card(CardTimelineInput c, DateTimeOffset now)
    {
        long created = Ms(c.Created), last = Math.Max(created, Ms(now));
        var states = c.States.OrderBy(s => s.At).ToList(); // stable: same-time states keep their order
        var cuts = new SortedSet<long> { created, last };
        void Cut(DateTimeOffset? t)
        {
            if (t is { } x && Ms(x) > created && Ms(x) < last) cuts.Add(Ms(x));
        }
        foreach (var s in states) { Cut(s.At); Cut(s.Until); }
        foreach (var r in c.Runs) { Cut(r.Queued); Cut(r.Started); Cut(r.Ended); }
        foreach (var s in c.Stalls.Concat(c.Holds)) { Cut(s.Start); Cut(s.End); }

        var points = cuts.ToList();
        var segs = new List<Seg>();
        var si = -1;
        for (var i = 0; i + 1 < points.Count; i++)
        {
            long a = points[i], b = points[i + 1];
            while (si + 1 < states.Count && Ms(states[si + 1].At) <= a) si++;
            var st = si >= 0 ? states[si] : null;
            var (category, done) = Base(st, a, c.Member);
            var member = st?.Member ?? c.Member;
            if (!done && category is not (TimeCategories.WaitingOnYou or TimeCategories.NotStarted))
            {
                var runs = c.Runs.Where(r => member is null || string.Equals(r.Member, member, StringComparison.OrdinalIgnoreCase)).ToList();
                if (In(c.Holds, a)) category = TimeCategories.WaitingForSlot;
                else if (In(c.Stalls, a)) category = TimeCategories.Stalled;
                else if (runs.Any(r => Ms(r.Started) <= a && a < (r.Ended is { } e ? Ms(e) : last))) category = TimeCategories.AgentWorking;
                else if (runs.Any(r => Ms(r.Queued) <= a && a < Ms(r.Started))) category = TimeCategories.WaitingForSlot;
                // A card with work for its member (stored queued) waits for a slot only while a run of it is in the
                // run queue (the span above); otherwise its member is busy elsewhere, its team is held, or a hand-back
                // waits for its sender's run: it waits on a teammate.
                else if (category == TimeCategories.WaitingForSlot) category = TimeCategories.WaitingOnTeammate;
            }
            // Waiting on a teammate is waiting on the card's member: its run (busy elsewhere, its sender's run) or its hand-back.
            Add(segs, new Seg(category, done, a, b, !done && category == TimeCategories.WaitingOnTeammate ? member : null));
        }

        bool open;
        long end;
        if (segs.Count == 0)
        {
            open = !(states.LastOrDefault()?.Done ?? false);
            end = created;
        }
        else
        {
            open = !segs[^1].Done;
            end = last;
            if (!open)
            {
                var k = segs.Count - 1;
                while (k > 0 && segs[k - 1].Done) k--;
                end = segs[k].Start; // the last time it entered Done
                // A reopen that lasted no time (told again at the very moment an expired deliverable's last activity ended it)
                // still moves the end to that moment: the time before it in Done was done before a reopen.
                for (var i = 1; i < states.Count; i++)
                {
                    var at = Ms(states[i].At);
                    if (at > end && at <= last && IsDone(states[i]) && !IsDone(states[i - 1])) end = at;
                }
            }
        }

        // The card's own bands as before: who a wait was on splits only its Live stretches (the deliverable reads them).
        var whole = new List<Seg>();
        foreach (var s in segs) Add(whole, s with { On = null });
        var bands = Clip(whole, created, end);
        var markers = new List<TimeMarker> { new(TimeMarkers.Planned, c.Created, c.Id) };
        if (c.Started is { } started) markers.Add(new(TimeMarkers.Started, started, c.Id));
        for (var i = 1; i < segs.Count; i++)
            if (segs[i - 1].Done && !segs[i].Done) markers.Add(new(TimeMarkers.Reopen, At(segs[i].Start), c.Id));
        markers.AddRange(c.Markers.Select(m => m with { Card = c.Id }));

        var how = open ? null
            : c.EndedHow is { } h && c.EndedAt is { } endedAt && Math.Abs(Ms(endedAt) - end) <= 1000 ? h : "done";
        var time = new TimeSummary(Iso(c.Created), c.Started is { } s0 ? Iso(s0) : null, open ? null : Iso(At(end)), how, open,
            end - created, c.Rebuilt, Breakdown(bands));
        var live = segs.Where(s => !s.Done).Select(s => new TimeBand(s.Category, At(s.Start), At(s.End), s.On)).ToList();
        return new CardTimeline(c.Id, c.Member, c.Title, time, bands, [.. markers.OrderBy(m => m.At)], live);
    }

    /// <summary>A card-less member's bands: its runs (Agent working, Stalled, Waiting for a slot), its questions and its wakes.</summary>
    public static IReadOnlyList<TimeBand> Loose(LooseInput l, DateTimeOffset now)
    {
        var last = Ms(now);
        var cuts = new SortedSet<long>();
        void Cut(DateTimeOffset? t)
        {
            if (t is { } x && Ms(x) <= last) cuts.Add(Ms(x));
        }
        foreach (var r in l.Runs) { Cut(r.Queued); Cut(r.Started); Cut(r.Ended ?? now); }
        var putBack = l.PutBack ?? [];
        foreach (var s in l.Stalls.Concat(l.Holds).Concat(l.Asks).Concat(l.Wakes).Concat(putBack)) { Cut(s.Start); Cut(s.End); }
        var points = cuts.ToList();
        var segs = new List<Seg>();
        for (var i = 0; i + 1 < points.Count; i++)
        {
            long a = points[i];
            var running = l.Runs.Any(r => Ms(r.Started) <= a && a < (r.Ended is { } e ? Ms(e) : last));
            string? category =
                running && In(l.Holds, a) ? TimeCategories.WaitingForSlot
                : running && In(l.Stalls, a) ? TimeCategories.Stalled
                : running ? TimeCategories.AgentWorking
                : In(l.Asks, a) ? TimeCategories.WaitingOnYou
                : l.Runs.Any(r => Ms(r.Queued) <= a && a < Ms(r.Started)) || In(putBack, a) ? TimeCategories.WaitingForSlot
                : In(l.Wakes, a) ? TimeCategories.Scheduled
                : null;
            if (category is not null) Add(segs, new Seg(category, false, a, points[i + 1]));
        }
        return [.. segs.Select(s => new TimeBand(s.Category, At(s.Start), At(s.End)))];
    }

    public static DeliverableTimeline Deliverable(DeliverableTimelineInput w, DateTimeOffset now)
    {
        long created = Ms(w.Created), last = Math.Max(created, Ms(now));
        var final = w.Ends.LastOrDefault();
        var open = final is null || final.ReopenAt is not null;
        var end = open ? last : Math.Clamp(Ms(final!.EndAt), created, last);

        var items = new List<Seg>();
        foreach (var card in w.Cards) items.AddRange(card.Live.Select(b => new Seg(b.Category, false, Ms(b.Start), Ms(b.End))));
        var loose = w.Loose.Select(l => (l, Bands: Loose(l, now))).ToList();
        foreach (var (_, bands) in loose) items.AddRange(bands.Select(b => new Seg(b.Category, false, Ms(b.Start), Ms(b.End))));
        // A host run asked in it, from its start (or queueing) to its end, or to now while it goes: the team waits on it.
        var hostRuns = (w.HostRuns ?? []).Select(h => (Run: h, Start: Ms(h.Start), End: Math.Min(h.End is { } e ? Ms(e) : last, last)))
            .Where(h => h.End > h.Start).ToList();
        items.AddRange(hostRuns.Select(h => new Seg(TimeCategories.WaitingOnHostRun, false, h.Start, h.End)));
        var done = w.Ends.Where(e => e.ReopenAt is not null).Select(e => (Start: Ms(e.EndAt), End: Ms(e.ReopenAt!.Value))).ToList();
        // What was asked of the person in it, before its end: an ask made after it is none of its time.
        var asked = (w.Asked ?? []).Select(a => (Start: Math.Max(Ms(a.Start), created), End: Math.Min(Ms(a.End), end), At: Ms(a.Start)))
            .Where(a => a.At <= end && a.End >= a.Start).Select(a => (a.Start, a.End)).ToList();
        var summary = Merge(items, done, asked, created, end);

        var rows = new List<TimelineRow>();
        foreach (var card in w.Cards)
            rows.Add(new TimelineRow(card.Id, card.Member, card.Title, ClipBands(card.Bands, created, end)));
        foreach (var (l, bands) in loose)
            rows.Add(new TimelineRow(null, l.Member, null, ClipBands(bands, created, end)));

        var markers = w.Cards.SelectMany(c => c.Markers).Concat(w.Loose.SelectMany(l => l.Markers)).ToList();
        foreach (var e in w.Ends)
        {
            if (e.How == "expired") markers.Add(new(TimeMarkers.Expired, e.ExpiredAt ?? e.EndAt));
            if (e.ReopenAt is { } r) markers.Add(new(TimeMarkers.Reopen, r));
        }
        var startedAt = w.Cards.Select(c => c.Time.StartedAt).Where(s => s is not null).Min(StringComparer.Ordinal);
        var time = new TimeSummary(Iso(w.Created), startedAt, open ? null : Iso(At(end)), open ? null : final!.How, open,
            end - created, w.Cards.Any(c => c.Time.Rebuilt), Breakdown(summary),
            MostWaitedOn(summary, w.Cards.SelectMany(c => c.Live).Where(b => b.Category == TimeCategories.WaitingOnTeammate && b.On is not null).ToList()),
            LongestHostRun(summary, hostRuns.Select(h => (h.Run, h.Start, h.End)).ToList()),
            WaitedForYouOf(summary, asked));
        return new DeliverableTimeline(w.Id, time, rows, summary, [.. markers.OrderBy(m => m.At)]);
    }

    /// <summary>
    /// How long it waited for the person: the time something asked was open, its own time in Done left out, and how much of
    /// that is Waiting on you in the summary (a card's open question is asked time too, so the second is never more than
    /// the first). Null when nothing was asked.
    /// </summary>
    private static WaitedForYou? WaitedForYouOf(IReadOnlyList<TimeBand> summary, IReadOnlyList<(long Start, long End)> asked)
    {
        long open = 0, still = 0;
        foreach (var band in summary)
        {
            long from = Ms(band.Start), to = Ms(band.End);
            if (band.Category == TimeCategories.WasDone) continue;
            if (band.Category == TimeCategories.WaitingOnYou)
            {
                open += to - from;
                still += to - from;
                continue;
            }
            // The union of the asks inside the band.
            var at = from;
            foreach (var a in asked.OrderBy(a => a.Start))
            {
                long start = Math.Max(a.Start, at), end = Math.Min(a.End, to);
                if (end <= start) continue;
                open += end - start;
                at = end;
            }
        }
        return asked.Count == 0 && still == 0 ? null : new WaitedForYou(open, still);
    }

    /// <summary>
    /// The host run the deliverable waited on longest: over the time its summary is Waiting on a host run, each moment counts
    /// for every run going then. The most (ties: the lower run number); null when nothing waited on one.
    /// </summary>
    private static HostRunWaited? LongestHostRun(IReadOnlyList<TimeBand> summary, IReadOnlyList<(HostRunSpan Run, long Start, long End)> runs)
    {
        if (runs.Count == 0) return null;
        var sums = new Dictionary<long, long>();
        foreach (var s in summary.Where(b => b.Category == TimeCategories.WaitingOnHostRun))
            foreach (var r in runs)
            {
                var overlap = Math.Min(Ms(s.End), r.End) - Math.Max(Ms(s.Start), r.Start);
                if (overlap > 0) sums[r.Run.RunId] = sums.GetValueOrDefault(r.Run.RunId) + overlap;
            }
        if (sums.Count == 0) return null;
        var top = sums.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
        return new HostRunWaited(top.Key, runs.First(r => r.Run.RunId == top.Key).Run.Task, top.Value);
    }

    /// <summary>
    /// Who the deliverable waited on most: over the time its summary is Waiting on a teammate, each moment counts once for
    /// every member a card was waiting on then. The most (ties: by name, ordinal); null when nothing waited.
    /// </summary>
    private static WaitedOn? MostWaitedOn(IReadOnlyList<TimeBand> summary, IReadOnlyList<TimeBand> waits)
    {
        var sums = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in summary.Where(b => b.Category == TimeCategories.WaitingOnTeammate))
        {
            long from = Ms(s.Start), to = Ms(s.End);
            var cuts = new SortedSet<long> { from, to };
            foreach (var w in waits)
            {
                if (Ms(w.Start) > from && Ms(w.Start) < to) cuts.Add(Ms(w.Start));
                if (Ms(w.End) > from && Ms(w.End) < to) cuts.Add(Ms(w.End));
            }
            var points = cuts.ToList();
            for (var i = 0; i + 1 < points.Count; i++)
            {
                long a = points[i], b = points[i + 1];
                foreach (var on in waits.Where(w => Ms(w.Start) <= a && a < Ms(w.End)).Select(w => w.On!).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    names.TryAdd(on, on);
                    sums[on] = sums.GetValueOrDefault(on) + (b - a);
                }
            }
        }
        var top = sums.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => names[kv.Key], StringComparer.Ordinal).FirstOrDefault();
        return top.Key is null ? null : new WaitedOn(names[top.Key], top.Value);
    }

    // ---------------------------------------------------------------- helpers

    private static bool IsDone(TimelineState s) => s.Done && s.Category != TimeCategories.Scheduled;

    private static (string Category, bool Done) Base(TimelineState? st, long at, string? member)
    {
        if (st is null) return (member is null ? TimeCategories.NotStarted : TimeCategories.WaitingForSlot, false);
        if (st.Category == TimeCategories.Scheduled)
        {
            if (st.Until is { } u && at >= Ms(u)) return st.Done ? (TimeCategories.WasDone, true) : (TimeCategories.Idle, false);
            return (TimeCategories.Scheduled, false);
        }
        return st.Done ? (TimeCategories.WasDone, true) : (st.Category, false);
    }

    /// <summary>Each moment from <paramref name="from"/> to <paramref name="to"/>: Was done inside <paramref name="done"/>, else the highest item there, else Idle; Waiting on a teammate and lower is Waiting on you inside <paramref name="asked"/>.</summary>
    private static IReadOnlyList<TimeBand> Merge(IReadOnlyList<Seg> items, IReadOnlyList<(long Start, long End)> done, IReadOnlyList<(long Start, long End)> asked, long from, long to)
    {
        var lowest = TimeCategories.Rank(TimeCategories.WaitingOnTeammate);
        var cuts = new SortedSet<long> { from, to };
        foreach (var s in items) { if (s.Start > from && s.Start < to) cuts.Add(s.Start); if (s.End > from && s.End < to) cuts.Add(s.End); }
        foreach (var d in done.Concat(asked)) { if (d.Start > from && d.Start < to) cuts.Add(d.Start); if (d.End > from && d.End < to) cuts.Add(d.End); }
        var points = cuts.ToList();
        var segs = new List<Seg>();
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var a = points[i];
            string category;
            if (done.Any(d => d.Start <= a && a < d.End)) category = TimeCategories.WasDone;
            else
            {
                category = TimeCategories.Idle;
                var best = TimeCategories.Rank(category);
                foreach (var s in items)
                    if (s.Start <= a && a < s.End && TimeCategories.Rank(s.Category) < best) (category, best) = (s.Category, TimeCategories.Rank(s.Category));
                if (best >= lowest && asked.Any(x => x.Start <= a && a < x.End)) category = TimeCategories.WaitingOnYou;
            }
            Add(segs, new Seg(category, false, a, points[i + 1]));
        }
        return [.. segs.Select(s => new TimeBand(s.Category, At(s.Start), At(s.End)))];
    }

    private static void Add(List<Seg> segs, Seg s)
    {
        if (s.End <= s.Start) return;
        if (segs.Count > 0 && segs[^1].Category == s.Category && segs[^1].Done == s.Done && segs[^1].End == s.Start && segs[^1].On == s.On)
            segs[^1] = segs[^1] with { End = s.End };
        else segs.Add(s);
    }

    private static List<TimeBand> Clip(IEnumerable<Seg> segs, long from, long to) =>
        [.. segs.Where(s => s.End > from && s.Start < to).Select(s => new TimeBand(s.Category, At(Math.Max(s.Start, from)), At(Math.Min(s.End, to))))];

    private static List<TimeBand> ClipBands(IEnumerable<TimeBand> bands, long from, long to) =>
        Clip(bands.Select(b => new Seg(b.Category, false, Ms(b.Start), Ms(b.End))), from, to);

    private static IReadOnlyList<TimeShare> Breakdown(IEnumerable<TimeBand> bands)
    {
        var sums = new Dictionary<string, long>();
        foreach (var b in bands) sums[b.Category] = sums.GetValueOrDefault(b.Category) + (Ms(b.End) - Ms(b.Start));
        return [.. TimeCategories.ByPriority.Where(c => sums.GetValueOrDefault(c) > 0).Select(c => new TimeShare(c, sums[c]))];
    }

    private static bool In(IReadOnlyList<ActivitySpan> spans, long at)
    {
        foreach (var s in spans) if (Ms(s.Start) <= at && at < Ms(s.End)) return true;
        return false;
    }

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    public static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
