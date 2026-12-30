using System.Globalization;

namespace Yawble.Core.Board;

/// <summary>
/// One Needs you entry: a deliverable declared complete with cards of it left out of Done (a tester's untested card, a
/// card still In Progress or To Do), so the person can move or close them. One entry per deliverable, naming its cards.
/// </summary>
/// <param name="Team">The cards' team.</param>
/// <param name="Deliverable">The completed deliverable.</param>
/// <param name="At">When the newest of its cards was raised.</param>
/// <param name="Title">The plain sentence the person reads ("Deliverable 12 completed but card 14 'Verify' is still In Progress").</param>
/// <param name="Cards">The cards left out, by id.</param>
public sealed record LeftOutEntry(string Team, long Deliverable, DateTimeOffset At, string Title, IReadOnlyList<CardRow> Cards);

/// <summary>
/// Cards left out of Done when their deliverable was declared complete, raised once to the person in Needs you.
/// <list type="bullet">
/// <item>On completion the board writes one trail line of kind <see cref="TrailKind"/> (from the board) on each card of
///   the deliverable still out of Done, except a card waiting on the person (in Needs You already, or blocked, failed
///   or asking): that line is the raise.</item>
/// <item>A card is raised once per completion of its work: another completion signal with nothing new on the card adds
///   no line. Once someone else has written on it (it was told again, reported on, moved by the person), a later
///   completion that still leaves it out raises it again.</item>
/// <item>The entry stands while a raised card is still out of Done and its deliverable's completion still ends it:
///   moving the card to Done, or new work on it, takes it out.</item>
/// </list>
/// </summary>
public static class LeftOutCards
{
    /// <summary>The trail line's kind that raises a card in Needs you.</summary>
    public const string TrailKind = "needs you";

    /// <summary>Whether the card, of a deliverable just declared complete, is left out of Done for the person to settle.</summary>
    public static bool Raisable(CardRow card) =>
        card.Lane != Lanes.Done && card.Lane != Lanes.NeedsYou && Lanes.Loudness(card.Status) == 0;

    /// <summary>Whether the card's trail already raises it: a raise line with only the board's own lines after it.</summary>
    public static bool AlreadyRaised(IReadOnlyList<TrailRow> trail)
    {
        var last = -1;
        for (var i = 0; i < trail.Count; i++)
            if (trail[i].Kind == TrailKind && trail[i].Source == BoardProjector.BoardSource) last = i;
        if (last < 0) return false;
        for (var i = last + 1; i < trail.Count; i++)
            if (trail[i].Source != BoardProjector.BoardSource) return false;
        return true;
    }

    /// <summary>
    /// Why the card is out of Done, in one plain sentence: what the Needs you entry and the card's left-out hint say.
    /// </summary>
    public static string Why(CardRow card, IReadOnlyList<TrailRow> trail, IReadOnlySet<string> testers)
    {
        if (card.Member is not { } member) return "Nobody started it.";
        var from = TesterRule.LatestAssignment(trail) + 1;
        switch (card.Status)
        {
            case "queued":
                return trail.Skip(from).Any(t => RunKinds.Contains(t.Kind) && string.Equals(t.Source, member, StringComparison.OrdinalIgnoreCase))
                    ? "It is still queued." : "Nobody started it.";
            case "running": return $"{member}'s run has not finished.";
            case Lanes.Stopped: return $"{member}'s run was stopped before it finished.";
            case "failed": return $"{member}'s run failed.";
            case "blocked": return $"{member} reported it blocked.";
            case "needs-decision": return $"{member} asked a question about it.";
            case "done": return "It was moved out of Done.";
        }
        var untested = TesterRule.UntestedTester(card, trail, testers);
        var who = untested ?? member;
        var end = TesterRule.LastRunEnd(trail, from, who);
        if (end is not null && end != TesterRule.RanAndHandedBack && end != TesterRule.RanWithoutHandBack)
            return end.Contains("exit -1)", StringComparison.Ordinal) ? $"{who}'s run was cut off before it finished."
                : end.Contains("exit ", StringComparison.Ordinal) ? $"{who}'s run failed before it finished."
                : $"{who}'s run ended without finishing it.";
        if (untested is not null) return $"{untested} has not tested it since it was last assigned.";
        return card.Placed ? "It was moved out of Done by hand." : "It was finished but not moved to Done.";
    }

    /// <summary>The trail kinds a member's run writes: a card with none since its latest assignment was not started.</summary>
    private static readonly HashSet<string> RunKinds = ["progress", "run ended", "handed back", "blocked", "asked", "failed", "stopped", "rate limited"];

    /// <summary>The raise line on the card's trail.</summary>
    public static string TrailLine(long deliverable, CardRow card) =>
        $"Raised in Needs You: deliverable {deliverable} completed but this card is still {LaneLabel(card.Lane)}. " +
        "Move it to Done, or give it to a member to finish.";

    /// <summary>"To Do", "In Progress", ... for a lane id; the id itself when it is none of the four.</summary>
    public static string LaneLabel(string lane)
    {
        foreach (var (id, label) in Lanes.All)
            if (id == lane) return label;
        return lane;
    }

    /// <summary>
    /// The entries standing now, oldest first: the raised cards still out of Done and still ended by their deliverable's
    /// completion, one entry per deliverable.
    /// </summary>
    public static IReadOnlyList<LeftOutEntry> Entries(BoardStore store) =>
        [.. store.RaisedLeftOutCards()
            .Where(r => Raisable(r.Card) && r.Card.Deliverable is not null)
            .GroupBy(r => (Team: r.Card.Team.ToLowerInvariant(), Deliverable: r.Card.Deliverable!.Value))
            .Select(g =>
            {
                var cards = g.Select(r => r.Card).OrderBy(c => c.Id).ToList();
                var at = g.Max(r => BoardStore.Time(r.RaisedAt));
                return new LeftOutEntry(cards[0].Team, g.Key.Deliverable, at, Title(g.Key.Deliverable, cards), cards);
            })
            .OrderBy(e => e.At).ThenBy(e => e.Deliverable)];

    /// <summary>
    /// One plain line: "Card 14 was left In Progress when deliverable 12 completed: move it to Done or give it back to a
    /// member."; with more cards, each with its lane: "Cards 14 (In Progress) and 15 (To Do) were left out of Done when
    /// deliverable 12 completed: move them to Done or give them back to a member."
    /// </summary>
    public static string Title(long deliverable, IReadOnlyList<CardRow> cards)
    {
        var d = deliverable.ToString(CultureInfo.InvariantCulture);
        if (cards.Count == 1)
            return $"Card {cards[0].Id.ToString(CultureInfo.InvariantCulture)} was left {LaneLabel(cards[0].Lane)} when deliverable {d} completed: move it to Done or give it back to a member.";
        var named = cards.Select(c => $"{c.Id.ToString(CultureInfo.InvariantCulture)} ({LaneLabel(c.Lane)})").ToList();
        var list = string.Join(", ", named.Take(named.Count - 1)) + " and " + named[^1];
        return $"Cards {list} were left out of Done when deliverable {d} completed: move them to Done or give them back to a member.";
    }
}
