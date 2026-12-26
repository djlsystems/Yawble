using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Concierge;

/// <summary>An update the watcher posted: the conversation, the stored message, and whether it asks for a review turn.</summary>
public sealed record WatchHit(string ConversationId, ConciergeMessageRow Message, bool FollowUp)
{
    /// <summary>The deliverable of the bus message it was posted for; null when it was posted for none (a watch that expired, a run's end that was lost).</summary>
    public long? Deliverable { get; init; }
}

/// <summary>
/// Keeps the Concierge's promises between turns, with no agent running: it reads the bus for what a person waits on
/// (a deliverable finished, a decision asked, a run failed, an agent blocked), matches each event against the active
/// watches (<see cref="WatchRow"/>), and posts each match into its conversation as an update. A deliverable watch ends
/// when the run that declared its deliverable complete ends (with one more update: the pull request per repository the
/// app left after that run's push), when the app itself declares it, or when it expires; any watch ends when it expires. Restart-safe: each watch remembers how far
/// it has read (since_seq), so events that arrived while the app was closed are posted at the next start. A declaring run
/// whose end never came (the app closed during it) ends its watch at the next start, once that run is not going.
/// </summary>
/// <param name="running">Whether a member ("team/name") has a run going now; by default the bus's (<see cref="BusEngine.IsRunningAsync"/>). Tests pass a fake.</param>
public sealed class ConciergeWatcher(ConciergeStore store, BusEngine bus, TimeProvider? clock = null, Func<string, CancellationToken, Task<bool>>? running = null)
{
    public static readonly IReadOnlyCollection<string> Types =
        [MessageTypes.DeliverableCompleted, MessageTypes.DeliverableExpired, MessageTypes.NeedsDecision, MessageTypes.Failed, MessageTypes.Blocked, MessageTypes.Completed];

    public static readonly TimeSpan DefaultLife = TimeSpan.FromHours(48);
    public static readonly TimeSpan MaxLife = TimeSpan.FromDays(7);
    public const int TextChars = 800;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, CancellationToken, Task<bool>> _running = running ?? bus.IsRunningAsync;
    private bool _startChecked;

    /// <summary>Reads the bus once and posts what the active watches were waiting for. Returns the updates posted.</summary>
    public async Task<IReadOnlyList<WatchHit>> PollAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var hits = new List<WatchHit>();
            // The first poll of this process that reads through also ends the watches whose declaring run's end was lost (below).
            var atStart = !_startChecked;
            var watches = store.ActiveWatches();
            if (watches.Count == 0) return Checked(hits);

            var now = _clock.GetUtcNow();
            foreach (var w in watches.Where(w => DateTimeOffset.Parse(w.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture) <= now).ToList())
            {
                if (!store.EndWatch(w.Id, "expired")) continue;
                var text = $"Stopped watching **{w.Team}**: {w.What} (no news within the time set for it).";
                var id = store.AddUpdate(w.ConversationId, text, w.Team, "expired", null);
                hits.Add(new WatchHit(w.ConversationId, store.Message(id)!, false));
                watches = watches.Where(x => x.Id != w.Id).ToList();
            }
            if (watches.Count == 0) return Checked(hits);

            var (end, messages) = await bus.MessagesSinceAsync(watches.Min(w => w.SinceSeq), Types, ct);
            var roots = new Dictionary<long, string?>();
            var threads = new Dictionary<long, IReadOnlyList<Message>>();
            var ended = new HashSet<long>();
            foreach (var m in messages)
            {
                var team = await TeamOfAsync(m, roots, ct);
                if (team is null) continue;
                // One update per conversation per event, even when two of its watches match (a deliverable and its team).
                var groups = watches
                    .Where(w => !ended.Contains(w.Id) && m.Seq > w.SinceSeq && Matches(w, m, team))
                    .GroupBy(w => w.ConversationId).ToList();
                if (groups.Count == 0) continue;
                var declaringEnd = m.Type is MessageTypes.Completed or MessageTypes.Failed && await EndsDeclaringRunAsync(m, threads, ct);
                foreach (var group in groups)
                {
                    if (Describe(m, team, declaringEnd) is { } update)
                    {
                        var id = store.AddUpdate(group.Key, update.Text, team, update.Kind, m.Seq);
                        hits.Add(new WatchHit(group.Key, store.Message(id)!, group.Any(w => w.FollowUp)) { Deliverable = m.CorrelationId });
                    }
                    // A deliverable's watch ends when it expires, when the person closed it (no declaring run follows),
                    // or when the run that declared it complete ended: that run's end carries the pull requests the app
                    // opened after its push, which the declaration itself comes too early to know.
                    if (EndsDeliverableWatch(m, declaringEnd))
                        foreach (var w in group.Where(w => w.Deliverable == m.CorrelationId))
                            if (store.EndWatch(w.Id, "done")) ended.Add(w.Id);
                }
            }
            if (atStart)
                foreach (var w in watches.Where(w => w.Deliverable is not null && !ended.Contains(w.Id)))
                    if (await LostDeclaringEndAsync(w.Deliverable!.Value, w.Team, ct) is { } text && store.EndWatch(w.Id, "done"))
                    {
                        var id = store.AddUpdate(w.ConversationId, text, w.Team, "done", null);
                        hits.Add(new WatchHit(w.ConversationId, store.Message(id)!, w.FollowUp));
                    }
            store.AdvanceWatches(end);
            return Checked(hits);
        }
        finally
        {
            _gate.Release();
        }
    }

    private IReadOnlyList<WatchHit> Checked(List<WatchHit> hits)
    {
        _startChecked = true;
        return hits;
    }

    /// <summary>
    /// Whether this event ends a deliverable's watch: it expired; it was declared by the app itself (no run of its own
    /// follows); or it is the end of the run that declared it complete.
    /// </summary>
    internal static bool EndsDeliverableWatch(Message m, bool declaringEnd) => m.Type switch
    {
        MessageTypes.DeliverableExpired => true,
        MessageTypes.DeliverableCompleted => m.Source.IndexOf('/') <= 0,
        MessageTypes.Completed or MessageTypes.Failed => declaringEnd,
        _ => false,
    };

    /// <summary>
    /// Whether a run's end (agent.completed / agent.failed) is that of the run that declared its deliverable complete:
    /// the deliverable's thread has a declaration by the same member before it, and no other run end of that member in
    /// between. Read from the bus, so it holds when the declaration was posted in an earlier poll or before a restart.
    /// </summary>
    internal async Task<bool> EndsDeclaringRunAsync(Message m, Dictionary<long, IReadOnlyList<Message>> threads, CancellationToken ct)
    {
        if (!threads.TryGetValue(m.CorrelationId, out var thread))
            threads[m.CorrelationId] = thread = await bus.DeliverableThreadAsync(m.CorrelationId, ct);
        var declared = thread.LastOrDefault(t => t.Type == MessageTypes.DeliverableCompleted && t.Seq < m.Seq);
        if (declared is null || !string.Equals(declared.Source, m.Source, StringComparison.OrdinalIgnoreCase)) return false;
        return !thread.Any(t => t.Seq > declared.Seq && t.Seq < m.Seq && t.Type is MessageTypes.Completed or MessageTypes.Failed
                                && string.Equals(t.Source, m.Source, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// At the first poll after a start: the update ending a deliverable's watch when a member declared it complete but
    /// that member's run end after the declaration never came (the app closed during the run) and no run of that member
    /// is going now. Null when it is not complete, its declaring run ended (its end ends the watch), or that member is
    /// running (its end will). The pull requests are not in a run end that never came, so they are said to be unknown.
    /// </summary>
    internal async Task<string?> LostDeclaringEndAsync(long deliverable, string team, CancellationToken ct)
    {
        var thread = await bus.DeliverableThreadAsync(deliverable, ct); // read now: a run end posted since this poll's read counts
        var declared = thread.LastOrDefault(t => t.Type == MessageTypes.DeliverableCompleted);
        if (declared is null || declared.Source.IndexOf('/') <= 0) return null;
        if (thread.Any(t => t.Seq > declared.Seq && t.Type is MessageTypes.Completed or MessageTypes.Failed
                            && string.Equals(t.Source, declared.Source, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (await _running(declared.Source, ct)) return null;
        return $"**{team}**'s deliverable #{deliverable} is finished, but the run that declared it never reported its end " +
               "(the app closed during it?), so its pull request is not known.";
    }

    private static bool Matches(WatchRow w, Message m, string team) => w.Deliverable is { } wf
        ? m.CorrelationId == wf
        : string.Equals(w.Team, team, StringComparison.OrdinalIgnoreCase);

    /// <summary>A member's message names its team in its source; the app's own (source "host") by its deliverable's root instruction.</summary>
    private async Task<string?> TeamOfAsync(Message m, Dictionary<long, string?> roots, CancellationToken ct)
    {
        var slash = m.Source.IndexOf('/');
        if (slash > 0) return m.Source[..slash];
        if (!roots.TryGetValue(m.CorrelationId, out var team))
        {
            var root = await bus.FindMessageAsync(m.CorrelationId, ct);
            team = root is not null && root.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)
                   && root.Type[MessageTypes.InstructionPrefix.Length..] is var target && target.IndexOf('/') is > 0 and var i
                ? target[..i]
                : null;
            roots[m.CorrelationId] = team;
        }
        return team;
    }

    /// <summary>What an event means to the person, in one line of markdown, and its kind (done, decision, failed, blocked).</summary>
    /// <param name="declaringEnd">The event is the end of the run that declared its deliverable complete: it says the
    /// pull request per repository the app left after that run's push (nothing when there are none).</param>
    public static (string Kind, string Text)? Describe(Message m, string team, bool declaringEnd = false)
    {
        var who = m.Source.IndexOf('/') is > 0 and var i ? m.Source[(i + 1)..] : null;
        var p = Payload(m);
        var by = who is null ? "" : $" · {who}";
        var prs = declaringEnd ? PullRequestWords(p) : null;
        if (prs is not null && m.Type == MessageTypes.Completed) return ("done", $"**{team}**'s deliverable #{m.CorrelationId}: {prs}");
        if (m.Type == MessageTypes.Completed) return null;
        if (prs is not null && Describe(m, team) is { } said) return (said.Kind, $"{said.Text.TrimEnd('.')}. {prs}");
        return m.Type switch
        {
            MessageTypes.DeliverableCompleted =>
                // A deliverable the person let close over a tester's FAIL says so.
                ("done", $"**{team}** finished{(Board.ClosedOverFail.Read(p).Count > 0 ? ", " + Board.ClosedOverFail.ConciergeWords : "")}: " +
                         Clip(Str(p, "delivered") ?? "the work is declared complete")),
            MessageTypes.DeliverableExpired =>
                ("expired", $"**{team}**'s deliverable #{m.CorrelationId} expired: {Clip(Str(p, "detail") ?? "nothing happened in it for too long")}. Telling the team something in it reopens it."),
            MessageTypes.NeedsDecision =>
                ("decision", $"**{team}**{by} needs your decision (question {m.Seq}): {Clip(Str(p, "question") ?? "")}"),
            MessageTypes.Blocked =>
                ("blocked", $"**{team}**{by} is blocked: {Clip(Str(p, "reason") ?? "no reason given")}"),
            // A run the person stopped is not a failure to tell them about.
            MessageTypes.Failed when Str(p, "failureClass") == FailureClasses.Stopped => null,
            MessageTypes.Failed when Str(p, "failureClass") == FailureClasses.NotBroughtIn =>
                ("failed", $"**{team}**{by}'s run finished, but " + Clip(Str(p, "reason") ?? "its work was not brought into the team repository")),
            MessageTypes.Failed =>
                ("failed", $"**{team}**{by}'s run {(Str(p, "failureClass") is { } fc && fc != FailureClasses.Failed ? $"ended ({fc})" : "failed")}: " +
                           Clip(Str(p, "reason") ?? "no reason given")),
            _ => null,
        };
    }

    /// <summary>
    /// The pull requests a declaring run's end carries (payload run.pullRequests, Teams.TeamRepoRunner.PullRequestsDetail),
    /// one per repository, main first and the others by name: "PR opened: &lt;url&gt;", "PR already open: &lt;url&gt;", for a
    /// repository set to never "no PR (set to never): &lt;where the work landed&gt;", else no pull request with what became of
    /// the push the app recorded (the row's "push", <see cref="PushWords"/>) and the reason (a repository other than main
    /// named first), joined by "; ". Null when there are none.
    /// </summary>
    internal static string? PullRequestWords(JsonObject? p)
    {
        if (p?["run"]?[Teams.TeamRepoRunner.PullRequestsDetail] is not JsonArray rows) return null;
        var lines = new List<string>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            var repo = Str(row, "repo");
            var named = repo is null || repo == Teams.TeamRepos.MainRepoName ? "" : repo + ": ";
            var url = Str(row, "url");
            lines.Add(named + (Str(row, "state") switch
            {
                Teams.DeliverablePullRequest.Opened => "PR opened: " + (url ?? "(the app was given no address)"),
                Teams.DeliverablePullRequest.Existing => "PR already open: " + (url ?? "(the app was given no address)"),
                Teams.DeliverablePullRequest.Direct => "no PR (set to never): " + Clip(Str(row, "reason") ?? "no reason recorded"),
                _ => PushWords(Str(row, "push")) + Clip(Str(row, "reason") ?? "no reason recorded"),
            }));
        }
        return lines.Count == 0 ? null : string.Join("; ", lines);
    }

    /// <summary>
    /// The start of a no-pull-request line, from the push outcome the app recorded (Teams.DeliverablePullRequest.Push):
    /// "branch pushed, no PR yet: " only when origin has the team's tip; "not pushed (no origin), no PR: ", "not pushed
    /// (pushing is off), no PR: ", "push failed, no PR: " or "branch not pushed, no PR: "; "no PR: " when none was recorded.
    /// </summary>
    internal static string PushWords(string? push) => push switch
    {
        Teams.DeliverablePullRequest.Pushed => "branch pushed, no PR yet: ",
        Teams.DeliverablePullRequest.NoOrigin => "not pushed (no origin), no PR: ",
        Teams.DeliverablePullRequest.PushOff => "not pushed (pushing is off), no PR: ",
        Teams.DeliverablePullRequest.PushFailed => "push failed, no PR: ",
        Teams.DeliverablePullRequest.NotPushed => "branch not pushed, no PR: ",
        _ => "no PR: ",
    };

    private static JsonObject? Payload(Message m)
    {
        try
        {
            return JsonNode.Parse(m.Payload) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonObject? o, string name) =>
        o?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Clip(string s) => s.Length <= TextChars ? s : s[..TextChars] + "…";
}
