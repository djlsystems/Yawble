using Yawble.Core.Bus;

namespace Yawble.Core.Board;

/// <summary>
/// A request the person answers in Needs you, as stored: <see cref="Key"/> is its id as a blocked report names it
/// ("ask:12" for a program or a CLI/API call, "host:97", "tool:3", "folder:2"). <see cref="End"/>: when it was decided, null
/// while it waits. <see cref="Deliverable"/>: null for a request made in none.
/// </summary>
public sealed record RequestSpan(long? Deliverable, string Key, DateTimeOffset Start, DateTimeOffset? End);

/// <summary>
/// How long a deliverable waited for the person. <see cref="Ms"/>: at least one thing asked of them was open (overlaps
/// counted once). <see cref="StoodStillMs"/>: the part of it that is the breakdown's Waiting on you share.
/// </summary>
public sealed record WaitedForYou(long Ms, long StoodStillMs)
{
    /// <summary>"Waited for the person: 13 h 0 m, stood still for 12 h 50 m of it": the time split's and the digest's words.</summary>
    public string Text => $"Waited for the person: {WaitedOn.Span(Ms)}, stood still for {WaitedOn.Span(StoodStillMs)} of it";
}

/// <summary>
/// When something asked of the person was open in a deliverable: its questions, its requests and its blocked reports. Pure:
/// a blocked report follows the rules of its Needs you entry (<see cref="NeedsYouRules.BlockedEntry"/>), read over time.
/// </summary>
internal static class PersonWaits
{
    /// <param name="requests">The deliverable's own requests.</param>
    /// <param name="requestOf">Any request a blocked report names, by its key; null: no such request (any more).</param>
    /// <param name="managerOf">A team's Manager by the team's name; null: it has none.</param>
    /// <param name="endOf">When a deliverable a report asks the person to close ended; null: it did not.</param>
    public static IReadOnlyList<ActivitySpan> Of(IReadOnlyList<Message> thread, IReadOnlyList<RequestSpan> requests, Func<string, RequestSpan?> requestOf,
        Func<string, string?> managerOf, Func<long, DateTimeOffset?> endOf, IReadOnlyList<CardTimeline> cards, DateTimeOffset now)
    {
        var spans = requests.Select(r => new ActivitySpan(r.Start, r.End ?? now)).ToList();
        foreach (var m in thread)
        {
            if (m.Type == MessageTypes.NeedsDecision)
                spans.Add(new ActivitySpan(m.OccurredAt, DecisionAnswers.Answer(m, thread)?.OccurredAt ?? now));
            else if (m.Type == MessageTypes.Blocked && Blocked(m, thread, requestOf, managerOf, endOf, cards, now) is { } span)
                spans.Add(span);
        }
        return spans;
    }

    /// <summary>The request keys the thread's blocked reports name, as <see cref="RequestSpan.Key"/> writes them.</summary>
    public static IEnumerable<string> NamedRequests(IReadOnlyList<Message> thread) =>
        thread.Where(m => m.Type == MessageTypes.Blocked).SelectMany(NeedsYouRules.RequestIdsOf).Select(Key);

    /// <summary>The deliverables the thread's blocked reports ask the person to close.</summary>
    public static IEnumerable<long> NamedCloses(IReadOnlyList<Message> thread) =>
        thread.Where(m => m.Type == MessageTypes.Blocked).SelectMany(NeedsYouRules.ClosesOf);

    private static ActivitySpan? Blocked(Message blocked, IReadOnlyList<Message> thread, Func<string, RequestSpan?> requestOf,
        Func<string, string?> managerOf, Func<long, DateTimeOffset?> endOf, IReadOnlyList<CardTimeline> cards, DateTimeOffset now)
    {
        var slash = blocked.Source.IndexOf('/');
        var manager = slash > 0 ? managerOf(blocked.Source[..slash]) : null;
        // A member's block is a question for its Manager: it reaches the person when the Manager has let it stand.
        var members = manager is not null && !Same(blocked.Source[(slash + 1)..], manager);
        var start = members ? blocked.OccurredAt + NeedsYouRules.ManagerAnswerGrace : blocked.OccurredAt;

        var end = now;
        void Ends(DateTimeOffset? at)
        {
            if (at is { } t && t < end) end = t;
        }
        // The person's word, a newer report, the blocked agent moving on, or (a member's block) the Manager acting on it.
        Ends(thread.FirstOrDefault(m => m.Seq > blocked.Seq
            && (m.Source == MessageTypes.PersonSource
                || m.Type == MessageTypes.Blocked
                || (Same(m.Source, blocked.Source) && m.Type is MessageTypes.Progress or MessageTypes.Handback or MessageTypes.DeliverableCompleted)
                || (members && m.Source.EndsWith("/" + manager, StringComparison.OrdinalIgnoreCase)
                    && (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) || m.Type == MessageTypes.NeedsDecision))))?.OccurredAt);

        var named = NeedsYouRules.RequestIdsOf(blocked);
        if (named.Count > 0)
        {
            // It stands while one of its requests is pending; a request that is gone waits for nobody.
            var known = named.Select(id => requestOf(Key(id))).OfType<RequestSpan>().ToList();
            if (known.Count == 0) return null;
            if (known.All(r => r.End is not null)) Ends(known.Max(r => r.End));
        }
        else if (NeedsYouRules.CardOf(blocked) is { } id && cards.FirstOrDefault(c => c.Id == id) is { } card)
            Ends(DoneFrom(card, blocked.OccurredAt));
        var closes = NeedsYouRules.ClosesOf(blocked).Select(endOf).ToList();
        if (closes.Count > 0 && closes.All(t => t is not null)) Ends(closes.Max());
        return end > start ? new ActivitySpan(start, end) : null;
    }

    /// <summary>The first moment from <paramref name="at"/> on that the card is in Done; null: it has not been since.</summary>
    private static DateTimeOffset? DoneFrom(CardTimeline card, DateTimeOffset at)
    {
        if (card.Live.Count == 0) return at;
        // Live is the card's time not in Done, oldest first, to now.
        foreach (var b in card.Live)
            if (b.Start <= at && at < b.End) at = b.End;
        return at >= card.Live[^1].End && card.Time.Open ? null : at;
    }

    /// <summary>"network:97" is another way to write "host:97".</summary>
    private static string Key(string id)
    {
        var key = id.Trim().ToLowerInvariant();
        return key.StartsWith("network:", StringComparison.Ordinal) ? "host:" + key["network:".Length..] : key;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
