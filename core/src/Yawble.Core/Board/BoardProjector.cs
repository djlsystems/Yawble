using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Board;

/// <summary>The board's four lanes, and which status sits in which.</summary>
public static class Lanes
{
    public const string Todo = "todo", InProgress = "in-progress", NeedsYou = "blocked", Done = "done";
    public static readonly (string Id, string Label)[] All = [(Todo, "To Do"), (InProgress, "In Progress"), (NeedsYou, "Needs You"), (Done, "Done")];
    /// <summary>The card's run was stopped by the person. Not a failure: In Progress, never Needs You.</summary>
    public const string Stopped = "stopped";

    public static readonly string[] Statuses = ["queued", "running", Stopped, "blocked", "needs-decision", "failed", "completed", "handback", "done"];

    public static string Of(string status) => status switch
    {
        "running" or Stopped => InProgress,
        "blocked" or "needs-decision" or "failed" => NeedsYou,
        "completed" or "handback" or "done" => Done,
        _ => Todo,
    };

    public static bool IsLane(string lane) => All.Any(l => l.Id == lane);

    /// <summary>How loudly a status calls for a person: a quieter one never overwrites a louder one.</summary>
    public static int Loudness(string status) => status switch { "failed" => 3, "blocked" => 2, "needs-decision" => 1, _ => 0 };

    /// <summary>
    /// Whether a stopped run leaves the card's status as it is: a card in Done (its work was delivered), or one
    /// louder than "stopped" (a question, a block or a failure still waits on the person).
    /// </summary>
    public static bool StopKeeps(string status, string lane) => lane == Done || Loudness(status) > 0;
}

/// <summary>
/// A card closed by a sweep: its deliverable ended (completed or closed) or its backlog item was archived.
/// </summary>
/// <param name="PriorStatus">The card's status before: needs-decision means it had a question to close.</param>
/// <param name="Deliverable">Its deliverable (the Manager's one summary is about it); null for a card with none.</param>
/// <param name="Cause">What ended it, in words ("deliverable 5 completed", "backlog item B7 archived").</param>
/// <param name="Note">The trail line written on the card (the audit line repeats it).</param>
public sealed record SweptCard(long Card, string Title, string Team, string? Member, string PriorStatus, long? Deliverable, string Cause, string Note);
/// <summary>
/// Keeps the stored cards in step with the bus. Read in order, once:
/// <list type="bullet">
/// <item>An instruction to a member makes its card for that deliverable, or puts new work on it (back to queued, To Do).
///   An instruction naming a planned card (tell's <c>card</c>) claims it for the member. A note to the Manager about a
///   card or a backlog item (payload <c>about</c> / <c>item</c>) makes no card. Nor does a retry (payload
///   <c>retryOfCards</c>): it is recorded on the cards it retries (BoardStore.AddRetry).</item>
/// <item>A member's reports move its card: progress to In Progress, blocked / a question / a failed run to Needs You,
///   a finished run or a hand-back to Done; a run that ended queued for the heavy-work lease with its work put back leaves
///   the card queued (its wait for the lease goes on). A louder status (failed, blocked, needs a decision) is not overwritten by a
///   quieter one until new work arrives. A card a person or the Manager placed keeps its lane, except for a give-up, until a
///   hand-back or a finished run newer than the move: then it follows its status again. A card placed in Done stays
///   there until new work arrives.
///   A run the person stopped (failure class "stopped") is not a failure: the card's status is "stopped" and it
///   stays in its lane; its trail says "stopped". A transcript rate limit (class "rate", reason says "rate limited")
///   is not a failed try either: the card keeps its status and its lane, and the trail's text is the reason. A usage
///   limit is also class "rate" and still fails the card. New work re-queues it as usual.</item>
/// <item>A tester's verdict is on its own card: a verdict line naming the card under test ("PASS 1475: card 1469 ...")
///   counts for the card the tester was told. A hand-back that names verdicts for other cards the tester was told
///   ("FAIL: card 12 ...") puts each on its card as a "verdict" line, and that card moves as on the tester's own hand-back
///   (see Handback).</item>
/// <item>The Manager's reports go only to its card of their deliverable, never to a card of another one; with none they
///   move no card. Its run that ends without a hand-back is its normal end ("run ended", never failed).</item>
/// <item>The deliverable declared complete sends its cards to Done, except members' cards waiting on a person, and marks the backlog
///   item dispatched as that deliverable "declared". A card it leaves out of Done (not one waiting on the person) is
///   raised once in Needs you (<see cref="LeftOutCards"/>).</item>
/// <item>The team's Manager is its member whose role is manager, whatever its name (<see cref="ManagerOf"/>).</item>
/// <item>Anything the team's Manager sends means it has seen the person's edits: the cards stop awaiting it.</item>
/// </list>
/// </summary>
public sealed class BoardProjector(BoardStore store)
{
    /// <summary>The team's testers; set by the board before each page of messages. None by default.</summary>
    public Func<string, IReadOnlySet<string>> TestersOf { get; set; } = _ => NoTesters;
    private static readonly IReadOnlySet<string> NoTesters = new HashSet<string>();

    /// <summary>
    /// The team's Manager by name (the member whose role is manager); set by the board before each page of messages.
    /// Null by default, and then a member called "Manager" is the Manager.
    /// </summary>
    public Func<string, string?> ManagerOf { get; set; } = _ => null;

    /// <summary>
    /// A deliverable's thread as the bus keeps it (its messages, any order), so a tester's hand-back is read over the same
    /// told card and card set as the completion check; set by the board before each page. Null for a deliverable it was
    /// not given: the board's own cards and trails are read instead.
    /// </summary>
    public Func<long, IReadOnlyList<Message>?> ThreadOf { get; set; } = _ => null;

    /// <summary>When the message being applied happened: the cards and their trails carry the work's own times.</summary>
    private string? _at;

    public void Apply(Message m)
    {
        _at = m.OccurredAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var (team, sender) = Split(m.Source);
        if (team is not null && IsManager(team, sender)) store.SetAwaitingManager(team, false);

        if (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
        {
            var (t, member) = Split(m.Type[MessageTypes.InstructionPrefix.Length..]);
            if (t is not null && member is not null) Instruction(m, t, member);
            return;
        }
        if (m.Type is MessageTypes.DeliverableCompleted or MessageTypes.DeliverableClosed or MessageTypes.DeliverableExpired)
        {
            DeliverableDone(m);
            return;
        }
        if (team is null || sender is null) return;
        var exact = store.CardOf(team, sender, m.CorrelationId);
        // A member with no card in the deliverable is most likely on its newest open card. The Manager is not: it runs
        // every deliverable, mostly without a card of its own, so its reports go only to its card in this deliverable.
        // A run's own lines (progress, run ended, failed) go only to the member's card in the run's deliverable: a run for a
        // deliverable where the member has no card writes no line on its older open card.
        var runLine = m.Type is MessageTypes.Progress or MessageTypes.Completed or MessageTypes.Failed;
        var card = exact ?? (IsManager(team, sender) || runLine ? null : store.OpenCardOf(team, sender));
        var p = Payload(m);
        // A tester's hand-back goes on the card it was told (and its time marker with it), not on its newest card.
        var read = m.Type == MessageTypes.Handback ? TesterRead(m, team, sender) : null;
        if (read is { } r && store.Card(r.Told) is { } toldCard && string.Equals(toldCard.Team, team, StringComparison.OrdinalIgnoreCase))
            exact = card = toldCard;
        // A card the member named (payload card) wins when it exists, is the team's and is the member's.
        if (m.Type is MessageTypes.Progress or MessageTypes.Blocked or MessageTypes.Handback && NamedCardId(p) is { } named)
        {
            if (CardRefusal(store.Card(named), team, sender) is { } why)
            {
                if (card is not null)
                    store.AddTrail(card.Id, BoardSource, "comment", $"{sender} named card {named}, which could not be used ({why}); " +
                        $"this {m.Type} went to the newest open card by the usual rule.", _at);
            }
            else
                exact = card = store.Card(named);
        }
        // The time of this deliverable's work goes on the member's card in it, or, with none (the Manager's own runs),
        // on the member's card-less work in the deliverable. Read before the report moves the card.
        var lastActivity = exact is null || m.Type != MessageTypes.Failed ? null : store.Trail(exact.Id).LastOrDefault()?.At;
        if (card is not null)
        {
            switch (m.Type)
            {
                case MessageTypes.Progress:
                    Report(card, sender, "running", Text(p, "status"), "progress", giveUp: false);
                    break;
                case MessageTypes.Blocked:
                    Report(card, sender, "blocked", Text(p, "reason"), "blocked", giveUp: true);
                    break;
                case MessageTypes.NeedsDecision:
                    Report(card, sender, "needs-decision", Text(p, "question"), "asked", giveUp: true);
                    break;
                // A run the person stopped is not a failure: the card says "stopped" (nothing runs it any more) but
                // keeps its lane (no Needs You), and the trail says "stopped".
                case MessageTypes.Failed when Text(p, "failureClass") == FailureClasses.Stopped:
                    Stopped(card, sender, Text(p, "reason"));
                    break;
                // A transcript rate limit is not a failed try: the card stays where it was. The trail records the reason.
                case MessageTypes.Failed when RateLimitedRun.Is(Text(p, "failureClass"), Text(p, "reason")):
                    store.AddTrail(card.Id, sender, "rate limited", Text(p, "reason") ?? "rate limited", _at);
                    break;
                case MessageTypes.Failed:
                    Report(card, sender, "failed", Text(p, "reason"), "failed", giveUp: true);
                    break;
                case MessageTypes.Completed when PutBack(m):
                    PutBack(card, sender, TesterRule.RunEndedText(p));
                    break;
                case MessageTypes.Completed:
                    Report(card, sender, "completed", TesterRule.RunEndedText(p), "run ended", giveUp: false);
                    break;
                case MessageTypes.Handback:
                    Handback(sender, card, Text(p, "delivered"), read);
                    break;
            }
        }
        Time(m, p, exact is null ? null : store.Card(exact.Id), sender, lastActivity);
    }

    /// <summary>The card id a member's report names (payload <c>card</c>), or null.</summary>
    public static long? NamedCardId(JsonObject? p) =>
        p?["card"] is JsonValue v && v.TryGetValue<long>(out var id) ? id : null;

    /// <summary>Why the member may not report on the card (it does not exist, is another team's, or is not the member's); null when it may.</summary>
    public static string? CardRefusal(CardRow? card, string team, string member)
    {
        if (card is null) return "there is no such card";
        if (!string.Equals(card.Team, team, StringComparison.OrdinalIgnoreCase)) return "it belongs to another team";
        if (!string.Equals(card.Member, member, StringComparison.OrdinalIgnoreCase))
            return card.Member is null ? "it is not assigned to anyone" : $"it belongs to {card.Member}, not {member}";
        return null;
    }

    /// <summary>
    /// What a report adds to the timeline. A hand-back and a question are markers. A run's end carries its stalls and
    /// lease waits (payload activity); a run the idle watchdog ended is a marker, and when its payload has no stalls (a run
    /// from before stalls were recorded), it was Stalled from its last sign of activity. A member's run that ends asking to be woken is
    /// Scheduled until the wake. A run the person stopped keeps its stalls and lease waits but is no watchdog end,
    /// and its card's status "stopped" is Idle time (not Blocked, not Agent working).
    /// </summary>
    private void Time(Message m, JsonObject? p, CardRow? card, string sender, string? lastActivity)
    {
        var cardId = card?.Id;
        long? deliverable = m.CorrelationId;
        switch (m.Type)
        {
            case MessageTypes.Handback:
                store.AddMarker(cardId, deliverable, sender, TimeMarkers.Handback, _at!);
                return;
            case MessageTypes.NeedsDecision:
                store.AddMarker(cardId, deliverable, sender, TimeMarkers.DecisionAsked, _at!);
                return;
            case MessageTypes.Completed or MessageTypes.Failed:
                break;
            default:
                return;
        }
        var stalls = Spans(p?["activity"]?["stalls"]);
        foreach (var (start, end) in stalls) store.AddSpan(cardId, deliverable, sender, "stall", start, end);
        foreach (var (start, end) in Spans(p?["activity"]?["holds"])) store.AddSpan(cardId, deliverable, sender, "hold", start, end);
        // Work put back to wait for the lease: an open lease wait from the run's end until the member's next run in the
        // deliverable starts (BoardTimeline ends it there).
        if (PutBack(m)) store.AddSpan(cardId, deliverable, sender, "hold", _at!, null);
        if (m.Type == MessageTypes.Failed && Text(p, "failureClass") == FailureClasses.Idle)
        {
            if (stalls.Count == 0 && TimelineRebuild.IdleSeconds(Text(p, "reason")) is { } n)
                store.AddSpan(cardId, deliverable, sender, "stall", TimelineRebuild.StallStart(lastActivity, _at!, n), _at!);
            store.AddMarker(cardId, deliverable, sender, TimeMarkers.WatchdogEnd, _at!);
        }
        if (m.Type == MessageTypes.Completed && card is not null && p?["wake"]?["at"] is JsonValue w && w.TryGetValue<string>(out var wakeText)
            && DateTimeOffset.TryParseExact(wakeText, "yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var wakeAt)
            && wakeAt > m.OccurredAt)
            store.AddScheduled(card, _at!, TimelineCalculator.Iso(wakeAt));
    }

    private static List<(string Start, string End)> Spans(JsonNode? node)
    {
        var list = new List<(string, string)>();
        if (node is not JsonArray a) return list;
        foreach (var s in a.OfType<JsonObject>())
            if (s["start"] is JsonValue sv && sv.TryGetValue<string>(out var start) && s["end"] is JsonValue ev && ev.TryGetValue<string>(out var end))
                list.Add((start, end));
        return list;
    }

    private void Instruction(Message m, string team, string member)
    {
        var p = Payload(m);
        var text = Text(p, "text") ?? "";
        var from = Who(m.Source);
        if (p?["about"] is not null || p?["item"] is not null) return; // a note to the Manager about a card or an item
        if (Retry(m, p, team, text, from)) return;
        if (p?["card"] is JsonValue v && v.TryGetValue<long>(out var claimed) && store.Card(claimed) is { } planned
            && string.Equals(planned.Team, team, StringComparison.OrdinalIgnoreCase))
        {
            // New work takes a card placed in Done back out of it, as an unplaced card.
            var keep = planned.Placed && planned.Lane != Lanes.Done;
            store.Save(planned with { Member = member, Deliverable = m.CorrelationId, Status = "queued", Lane = keep ? planned.Lane : Lanes.Todo, Placed = keep }, _at);
            store.Unend(planned.Id);
            store.AddTrail(planned.Id, from, "assigned", $"Assigned to {member}: {text}", _at);
            return;
        }
        if (store.CardOf(team, member, m.CorrelationId) is { } card)
        {
            // The person's word to a member that asked them something answers it.
            if (m.Source == MessageTypes.PersonSource && card.Status == "needs-decision")
                store.AddMarker(card.Id, card.Deliverable, member, TimeMarkers.DecisionAnswered, _at!);
            var keep = card.Placed && card.Lane != Lanes.Done;
            store.Save(card with { Status = "queued", Lane = keep ? card.Lane : Lanes.Todo, Placed = keep }, _at);
            store.Unend(card.Id); // new work: a card its deliverable's end ended is live again
            store.AddTrail(card.Id, from, "told", text, _at);
            return;
        }
        // Only work makes a card: the person starting a deliverable, or a teammate (the Manager) telling a member. The app's
        // own notices (the idle reminder, a wake) and the person's replies inside a deliverable (an answer to a question)
        // are not new work: they go on the trail of the deliverable's cards, if it has any.
        if (m.Source == MessageTypes.HostSource || (m.Source == MessageTypes.PersonSource && m.CausationSeq is not null))
        {
            foreach (var c in store.CardsOfDeliverable(m.CorrelationId).Where(c => c.Lane != Lanes.Done).Take(1))
                store.AddTrail(c.Id, from, m.Source == MessageTypes.HostSource ? "notice" : "told", text, _at);
            return;
        }
        var item = store.ItemDispatchedAs(m.CorrelationId);
        var fresh = store.AddCard(team, member, item?.Label, Title(text), text, "queued", Lanes.Todo, m.CorrelationId, _at);
        store.AddTrail(fresh.Id, from, "told", text, _at);
    }

    /// <summary>
    /// A retry of blocked work (payload <c>retryOfCards</c>, Integrations/NetworkAsks.cs): a host the person allowed once
    /// nothing was open for the member starts a deliverable for the Manager. It makes no card of its own: each named card
    /// of the team records it as a retry (its deliverable) with a trail line. False when none of the cards is the team's
    /// (deleted since): then it is an ordinary instruction.
    /// </summary>
    private bool Retry(Message m, JsonObject? p, string team, string text, string from)
    {
        if (p?["retryOfCards"] is not JsonArray ids) return false;
        var cards = ids.OfType<JsonValue>().Select(v => v.TryGetValue<long>(out var id) ? store.Card(id) : null)
            .Where(c => c is not null && string.Equals(c.Team, team, StringComparison.OrdinalIgnoreCase)).Select(c => c!).DistinctBy(c => c.Id).ToList();
        if (cards.Count == 0) return false;
        foreach (var card in cards)
        {
            store.AddRetry(card.Id, m.CorrelationId, _at);
            store.AddTrail(card.Id, from, "retry", $"Retried in deliverable {m.CorrelationId}: {text}", _at);
        }
        return true;
    }

    /// <summary>
    /// A hand-back goes on the run's card ("handed back"): for a tester with a told card, that card (see Apply). A
    /// tester's hand-back is read as the completion check reads it (TesterVerdicts.OfHandback, over the told card, the
    /// cards the tester was told and the deliverable's cards of <paramref name="read"/>): a verdict line naming the card
    /// under test or any card the tester was not told is the tester's verdict on its own card. Each verdict on another card
    /// the tester was told is a "verdict" line there ("FAIL from X's hand-back on card M: line") and moves that card as the
    /// tester's hand-back on it would. The run's card gets the board's "No verdict on this card in ..." note, so the
    /// hand-back does not count as testing it, only when its verdicts all go to the tester's other told cards.
    /// </summary>
    private void Handback(string sender, CardRow card, string? delivered, (long Told, IReadOnlySet<long> ToldCards, IReadOnlySet<long> Cards)? read)
    {
        IReadOnlyList<NamedVerdict> verdicts = read is { } r ? TesterVerdicts.OfHandback(delivered, r.Told, r.ToldCards, r.Cards) : [];
        var elsewhere = verdicts.Where(v => v.Card != card.Id).ToList();
        string? note = null;
        if (verdicts.Count != 0 && elsewhere.Count == verdicts.Count)
            note = $"{TesterRule.NoVerdictPrefix}{sender}'s hand-back: it gives its verdict to " +
                   string.Join(", ", elsewhere.Select(v => v.Card).Distinct().Select(c => $"card {c}")) + ".";
        Report(card, sender, "handback", delivered, "handed back", giveUp: false, note);
        foreach (var v in elsewhere)
            if (store.Card(v.Card) is { } other)
                Report(other, sender, "handback", $"{v.Verdict} from {sender}'s hand-back on card {card.Id}: {v.Line}", TesterRule.VerdictKind, giveUp: false);
    }

    /// <summary>
    /// How a tester's hand-back is read: the card it was told, every card it was told and the deliverable's card ids, as
    /// the completion check reads them (TesterVerdicts.ToldCard, ToldCards and CardsOf over the thread before the
    /// hand-back, with the board's cards of the deliverable). A card told in the deliverable and claimed by another
    /// deliverable since is still a told card and one of the cards. Without the thread (<see cref="ThreadOf"/>), the
    /// board's cards of the deliverable and their "Assigned to member:" lines (the newest is the told card). Null for a
    /// non-tester and a tester told no card.
    /// </summary>
    private (long Told, IReadOnlySet<long> ToldCards, IReadOnlySet<long> Cards)? TesterRead(Message m, string team, string sender)
    {
        if (!TestersOf(team).Contains(sender)) return null;
        var board = store.CardsOfDeliverable(m.CorrelationId).Select(c => c.Id);
        if (ThreadOf(m.CorrelationId) is { } thread)
        {
            var before = thread.Where(t => t.Seq < m.Seq).ToList();
            return TesterVerdicts.ToldCard(before, team, sender) is { } told
                ? (told, TesterVerdicts.ToldCards(before, team, sender), TesterVerdicts.CardsOf(board, before))
                : null;
        }
        return ToldCards(team, sender, m.CorrelationId) is ({ } assigned, var all) ? (assigned, all, board.ToHashSet()) : null;
    }

    /// <summary>
    /// The cards a member was told in the deliverable with a card (tell's <c>card</c>): of the deliverable's cards, those
    /// with an "Assigned to member:" line; Last is the one with the newest such line, null when it was told none.
    /// </summary>
    private (long? Last, IReadOnlySet<long> All) ToldCards(string team, string member, long deliverable)
    {
        var prefix = $"Assigned to {member}:";
        long? told = null;
        var all = new HashSet<long>();
        var newest = long.MinValue;
        foreach (var c in store.CardsOfDeliverable(deliverable))
        {
            if (!string.Equals(c.Team, team, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var t in store.Trail(c.Id))
                if (t.Kind == "assigned" && t.Text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    all.Add(c.Id);
                    if (t.Id <= newest) continue;
                    newest = t.Id;
                    told = c.Id;
                }
        }
        return (told, all);
    }

    private void Report(CardRow card, string sender, string status, string? text, string kind, bool giveUp, string? note = null)
    {
        var louder = Lanes.Loudness(status) >= Lanes.Loudness(card.Status);
        var next = louder ? status : card.Status;
        // A member's hand-back or finished run newer than the move ends the placement: the card follows its status
        // again. A card placed in Done stays there.
        var unplace = card.Placed && card.Lane != Lanes.Done && (status is "completed" or "handback") && NewerThanMove(card);
        var placed = card.Placed && !unplace;
        var lane = placed && !giveUp ? card.Lane : Lanes.Of(next);
        store.AddTrail(card.Id, sender, kind, text ?? kind, _at);
        if (note is not null) store.AddTrail(card.Id, BoardSource, "comment", note, _at);
        // Someone else's hand-back or finished run does not put a tester's card in Done.
        string? untested = null;
        if (lane == Lanes.Done && card.Lane != Lanes.Done
            && (untested = TesterRule.UntestedTester(card, store.Trail(card.Id), TestersOf(card.Team))) is not null)
        {
            lane = card.Lane == Lanes.Todo ? Lanes.InProgress : card.Lane;
            store.AddTrail(card.Id, BoardSource, "comment", $"Not Done yet: {untested} has not tested it since it was last assigned. " +
                $"Give it to {untested} with tell (card: {card.Id}), or move it to done with the reason in note.", _at);
        }
        store.Save(card with { Status = next, Lane = lane, Placed = placed }, _at);
    }

    /// <summary>
    /// Whether the report being applied happened after the card's newest move (its newest "moved" trail line); true for a
    /// card with no move on its trail.
    /// </summary>
    private bool NewerThanMove(CardRow card)
    {
        var moved = store.Trail(card.Id).LastOrDefault(t => t.Kind == "moved");
        return moved is null || _at is null || BoardStore.Time(_at) > BoardStore.Time(moved.At);
    }

    /// <summary>
    /// The person stopped the member's run. The card says "stopped" and stays in its lane (To Do or In
    /// Progress; never Needs You, no give-up). A card in Done, or one that calls louder for the person (a question, a
    /// block, a failure), keeps its status: <see cref="Lanes.StopKeeps"/>.
    /// </summary>
    private void Stopped(CardRow card, string sender, string? reason)
    {
        store.AddTrail(card.Id, sender, "stopped", reason ?? "stopped", _at);
        if (Lanes.StopKeeps(card.Status, card.Lane)) return;
        store.Save(card with { Status = Lanes.Stopped }, _at);
    }

    /// <summary>
    /// Whether a run's end put its work back on the member's queue to wait for the heavy-work lease (it ended still queued
    /// for it, without a hand-back): the work is not finished, it goes again when the lease frees.
    /// </summary>
    private static bool PutBack(Message m) =>
        m.Type == MessageTypes.Completed && Triggers.WakeManagerPolicy.RequeuedOf(m).Count > 0;

    /// <summary>
    /// A run that ended queued for the lease with its work put back: the card stays queued in its working lane (To Do, or
    /// In Progress when it was there; a placed card keeps its lane), never Done. A louder status (a question, a block, a
    /// failure) is kept. The trail says the run ended and its work waits for the lease.
    /// </summary>
    private void PutBack(CardRow card, string sender, string? text)
    {
        store.AddTrail(card.Id, sender, "run ended", $"{text ?? "run ended"}; its work waits for the heavy-work lease and goes again when it is free", _at);
        if (Lanes.Loudness(card.Status) > 0) return;
        var lane = card.Placed ? card.Lane : card.Lane == Lanes.InProgress ? Lanes.InProgress : Lanes.Todo;
        store.Save(card with { Status = "queued", Lane = lane }, _at);
    }

    /// <summary>Who the board's own comments are from.</summary>
    public const string BoardSource = "board";

    /// <summary>
    /// The deliverable ended. Completed: its cards go to Done, except members' cards waiting on a person (the Manager's
    /// own card goes, failed or blocked too) and a tester's untested card whose tester's run did not end by itself.
    /// Closed (by the person) or expired (by the app): every card of it goes to Done, a waiting one too: nobody works
    /// it any more. Either way every card not ended yet records the end: when, and how (completed, closed or
    /// expired); an expired deliverable's end is its last real activity, so the expiry adds no time to a card.
    /// </summary>
    private void DeliverableDone(Message m)
    {
        var how = m.Type switch { MessageTypes.DeliverableClosed => "closed", MessageTypes.DeliverableExpired => "expired", _ => "completed" };
        var p = Payload(m);
        var lastActivity = m.Type == MessageTypes.DeliverableExpired && Text(p, "endedAt") is { } la ? la : null;
        // The cards the person accepted closing over a tester's FAIL go to Done whatever their status and the tester rule.
        var overFail = m.Type == MessageTypes.DeliverableCompleted
            ? ClosedOverFail.Read(p).GroupBy(e => e.Card).ToDictionary(g => g.Key, g => g.Last())
            : [];
        var team = Split(m.Source).Team;
        foreach (var card in store.CardsOfDeliverable(m.CorrelationId))
        {
            if (overFail.Remove(card.Id, out var accepted))
            {
                AcceptedOverFail(card, accepted);
                continue;
            }
            if (m.Type == MessageTypes.DeliverableExpired)
            {
                if (card.Lane == Lanes.Done && card.EndedAt is not null) continue;
                // The card's time ends at the deliverable's last activity, not at the expiry.
                if (card.Lane != Lanes.Done) store.Save(card with { Status = "done", Lane = Lanes.Done }, _at, lastActivity);
                store.AddTrail(card.Id, Who(m.Source), "deliverable expired", Text(p, "detail") ?? "expired: nothing happened in it for too long", _at);
                store.AddMarker(card.Id, card.Deliverable, card.Member, TimeMarkers.Expired, _at!);
                continue;
            }
            // A card waiting on the person (Needs You) goes to Done with the deliverable, completed or closed: nobody works it
            // any more. Its unanswered question is closed as obsolete by the board's sweep (see Swept).
            if (m.Type is MessageTypes.DeliverableClosed or MessageTypes.DeliverableCompleted && card.Lane != Lanes.Done
                && (card.Lane == Lanes.NeedsYou || Lanes.Loudness(card.Status) > 0))
            {
                var closed = m.Type == MessageTypes.DeliverableClosed;
                var cause = $"deliverable {m.CorrelationId} {(closed ? "closed" : "completed")}";
                var note = $"closed with deliverable {m.CorrelationId}, {(closed ? "closed" : "completed")}";
                if (closed && Text(p, "reason") is { } why) note += $" ({why})";
                if (card.Status == "needs-decision") note += "; its unanswered question was closed as obsolete";
                store.Save(card with { Status = "done", Lane = Lanes.Done }, _at);
                store.AddTrail(card.Id, Who(m.Source), closed ? "deliverable closed" : "deliverable done", note, _at);
                Swept.Add(new SweptCard(card.Id, card.Title, card.Team, card.Member, card.Status, m.CorrelationId, cause, note));
                continue;
            }
            // A member's card waiting on the person stays; the Manager's own card of the deliverable ends with it.
            if (Lanes.Loudness(card.Status) > 0 && !IsManager(card.Team, card.Member)) continue;
            // Declaring the deliverable complete leaves out a tester's card the tester has not tested, and says why.
            // A tester whose run ended by itself without a verdict has finished with the card: it goes to Done, and says so.
            string? noVerdictBy = null;
            if (m.Type == MessageTypes.DeliverableCompleted && card.Lane != Lanes.Done
                && store.Trail(card.Id) is var trail && TesterRule.UntestedTester(card, trail, TestersOf(card.Team)) is { } untested)
            {
                if (card.Status is "completed" or "handback") noVerdictBy = TesterRule.FinishedRunTester(card, trail, TestersOf(card.Team));
                if (noVerdictBy is null)
                {
                    store.AddTrail(card.Id, BoardSource, "comment", $"Left out of Done when the deliverable was declared complete: {untested} has not " +
                        $"tested it since it was last assigned. Give it to {untested} with tell (card: {card.Id}), or move it to done with the reason in note.", _at);
                    continue;
                }
            }
            store.Save(card with { Status = "done", Lane = Lanes.Done }, _at);
            if (noVerdictBy is not null)
                store.AddTrail(card.Id, BoardSource, "comment", $"Done with deliverable {m.CorrelationId}: {noVerdictBy} finished without a verdict on this card.", _at);
            if (m.Type == MessageTypes.DeliverableClosed)
                store.AddTrail(card.Id, Who(m.Source), "deliverable closed", Text(Payload(m), "reason") ?? "closed without being declared complete", _at);
            else
                store.AddTrail(card.Id, Who(m.Source), "deliverable done", Text(Payload(m), "delivered") ?? "the work is declared complete", _at);
        }
        // A listed card of another deliverable of the same team (claimed elsewhere since) is closed the same way.
        foreach (var accepted in overFail.Values)
            if (store.Card(accepted.Card) is { } other && (team is null || string.Equals(other.Team, team, StringComparison.OrdinalIgnoreCase)))
                AcceptedOverFail(other, accepted);
        var endedAt = m.Type == MessageTypes.DeliverableExpired && Text(p, "endedAt") is { } last ? last : _at!;
        store.EndCardsOf(m.CorrelationId, how, endedAt);
        if (m.Type == MessageTypes.DeliverableCompleted) RaiseLeftOut(m.CorrelationId);
        if (m.Type == MessageTypes.DeliverableCompleted && store.ItemDispatchedAs(m.CorrelationId) is { State: "ready" } item) store.SaveItem(item with { State = "declared" });
    }

    /// <summary>
    /// The cards a deliverable's end moved out of Needs You to Done since the board last took them (<see cref="BoardService"/>
    /// closes their questions, writes their audit lines and tells the Manager once per deliverable).
    /// </summary>
    public List<SweptCard> Swept { get; } = [];

    /// <summary>How many cards were raised in Needs you as left out of Done since this projector was made.</summary>
    public int LeftOutRaised { get; private set; }

    /// <summary>
    /// The deliverable was declared complete: each card of it still out of Done, other than one waiting on the person, is
    /// raised once in Needs you (<see cref="LeftOutCards"/>).
    /// </summary>
    private void RaiseLeftOut(long deliverable)
    {
        foreach (var card in store.CardsOfDeliverable(deliverable).OrderBy(c => c.Id))
        {
            if (!LeftOutCards.Raisable(card) || LeftOutCards.AlreadyRaised(store.Trail(card.Id))) continue;
            store.AddTrail(card.Id, BoardSource, LeftOutCards.TrailKind, LeftOutCards.TrailLine(deliverable, card), _at);
            LeftOutRaised++;
        }
    }

    /// <summary>
    /// The person accepted closing the card over a tester's FAIL (or as won't do): it goes to Done, and its trail says
    /// so from the board ("Closed over a FAIL, accepted by the person: ..." / "Won't do, accepted by the person: ...").
    /// </summary>
    private void AcceptedOverFail(CardRow card, ClosedOverFailEntry accepted)
    {
        store.Save(card with { Status = "done", Lane = Lanes.Done }, _at);
        store.AddTrail(card.Id, BoardSource, accepted.TrailKind, accepted.Line, _at);
    }

    /// <summary>A card's title from an instruction: its first line, without markdown markers.</summary>
    public static string Title(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ')).FirstOrDefault(l => l.Length > 0) ?? "(no text)";
        return line.Length <= 80 ? line : line[..79] + "…";
    }

    /// <summary>
    /// Whether the member is the team's Manager: the member <see cref="ManagerOf"/> names for the team (any case), or,
    /// only when it names none, a member called "Manager". A member called "Manager" on a team whose Manager is someone
    /// else is an ordinary member.
    /// </summary>
    private bool IsManager(string? team, string? member)
    {
        if (member is null) return false;
        var manager = team is null ? null : ManagerOf(team);
        return string.Equals(member, manager ?? "Manager", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Team, string? Member) Split(string qualified) =>
        qualified.IndexOf('/') is > 0 and var i ? (qualified[..i], qualified[(i + 1)..]) : (null, null);

    private static string Who(string source) =>
        source == MessageTypes.PersonSource ? "you" : source == MessageTypes.HostSource ? "schedule" : Split(source).Member ?? source;

    private static JsonObject? Payload(Message m)
    {
        try { return JsonNode.Parse(m.Payload) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? Text(JsonObject? p, string name) =>
        p?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}
