using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>
/// What the person said yes to, so the deliverable may be declared complete over a tester's FAIL on a card.
/// <see cref="Kind"/> is <see cref="Accepted"/> (the FAIL is accepted as is) or <see cref="WontDo"/> (the card will not be
/// done). Stored on the needs_decision as <c>closeOverFail: { card, kind, reason }</c> and, when the person picks the yes
/// option, on the answer as <c>closeOverFail: { card, kind, reason, decision }</c>.
/// </summary>
public sealed record CloseOverFail(long Card, string Kind, string? Reason)
{
    public const string Accepted = "accepted", WontDo = "wont-do";

    /// <summary>needs_decision's <c>kind</c> argument: accept-fail (or accepted) and wont-do.</summary>
    public static string ParseKind(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        "accept-fail" or "accepted" or "accept" => Accepted,
        "wont-do" or "won't-do" or "wontdo" => WontDo,
        _ => throw new BusRefusal("bad_decision", "kind must be accept-fail (accept the FAIL and close) or wont-do (the card will not be done)"),
    };

    public JsonObject ToJson() => new() { ["card"] = Card, ["kind"] = Kind, ["reason"] = Reason };

    public static CloseOverFail? Read(JsonNode? node) =>
        node is JsonObject o && o["card"] is JsonValue c && c.TryGetValue<long>(out var card)
        && o["kind"] is JsonValue k && k.TryGetValue<string>(out var kind) && kind is Accepted or WontDo
            ? new CloseOverFail(card, kind, o["reason"] is JsonValue r && r.TryGetValue<string>(out var reason) ? reason : null)
            : null;
}

/// <summary>A card closed over a FAIL, as the DeliverableCompleted payload's <c>closedOverFail</c> lists it.</summary>
public sealed record FailClosure(long Card, string Tester, string FailLine, string Kind, string? Reason);

/// <summary>
/// A card whose latest tester verdict in the deliverable is FAIL, and the person's yes to close over it (if any).
/// <see cref="FailSeq"/> is the hand-back the FAIL came from; <see cref="ToldCard"/> is the card the tester was told when it
/// handed back (null when it was told none), which differs from <see cref="Card"/> when the FAIL names another card.
/// </summary>
public sealed record OutstandingFail(long Card, string Tester, string FailLine, long FailSeq, CloseOverFail? Yes, long? ToldCard = null);

/// <summary>A verdict line of a hand-back that names its card: "FAIL: card 12 ..." gives (12, FAIL, the line).</summary>
public sealed record NamedVerdict(long Card, string Verdict, string Line);

/// <summary>
/// The testers' verdicts in a deliverable, read from their hand-backs.
/// <list type="bullet">
/// <item>A hand-back's verdict (<see cref="Of"/>) is how it starts: PASS or FAIL (any case, after trimming and any leading
///   Markdown such as <c>**</c> or <c>#</c>; PASSED / FAILED count too). Anything else has no verdict.</item>
/// <item>A named verdict (<see cref="Named"/>) is any line that starts that way and names "card N" before any other card
///   number on that line. One hand-back can name several cards.</item>
/// <item>A hand-back counts only when its tester has a told card: the card of the tester's latest instruction in the
///   deliverable (before the hand-back) that carries <c>card</c> (tell's card). With no such instruction it belongs to no card.</item>
/// <item>The deliverable's cards are the set the caller passes: the board's cards of the deliverable and the cards told in
///   its thread. A named verdict about one of them is recorded on that card. When a hand-back names one or more of them,
///   only those cards get its verdicts; the told card gets nothing unless it is named.</item>
/// <item>A hand-back that names none of the deliverable's cards gives its opening verdict to the told card.</item>
/// <item>Testers are the members <see cref="Board.TesterRule.IsTester(MemberRow)"/> says are (as BoardProjector.TestersOf).</item>
/// <item>A card's latest verdict counts: a later PASS (from any tester) clears an earlier FAIL.</item>
/// <item>The person's yes (the answer that picked the decision's <see cref="DecisionActions.CloseOverFail"/> option) counts for a FAIL
///   it came after; a FAIL after the yes needs a yes of its own.</item>
/// </list>
/// </summary>
public static class TesterVerdicts
{
    public const string Pass = "PASS", Fail = "FAIL";

    /// <summary>Longest FAIL line quoted (the rest is cut with "...").</summary>
    public const int MaxFailLine = 300;

    /// <summary>PASS, FAIL or null, from how the hand-back starts.</summary>
    public static string? Of(string? delivered) => Opening(StripLead(delivered));

    private static string? Opening(string t)
    {
        foreach (var (word, verdict) in new[] { ("PASSED", Pass), ("FAILED", Fail), ("PASS", Pass), ("FAIL", Fail) })
            if (t.StartsWith(word, StringComparison.OrdinalIgnoreCase) && (t.Length == word.Length || !char.IsLetterOrDigit(t[word.Length])))
                return verdict;
        return null;
    }

    private static readonly Regex CardNumber = new(@"\bcard\s*#?\s*(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The verdicts <paramref name="delivered"/> names, in order: each line that starts with PASS/PASSED/FAIL/FAILED (after
    /// the same leading-Markdown strip as <see cref="Of"/>) and names "card N", with N the first card number on that line.
    /// Line is that line, trimmed and cut like <see cref="FirstLine"/>.
    /// </summary>
    public static IReadOnlyList<NamedVerdict> Named(string? delivered)
    {
        var found = new List<NamedVerdict>();
        foreach (var raw in (delivered ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (Opening(StripLead(line)) is not { } verdict) continue;
            var match = CardNumber.Match(line);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var card)) continue;
            found.Add(new NamedVerdict(card, verdict, FirstLine(line)));
        }
        return found;
    }

    /// <summary>The FAIL line quoted: the hand-back's first line, trimmed, at most <see cref="MaxFailLine"/> characters.</summary>
    public static string FirstLine(string delivered)
    {
        var t = delivered.Trim();
        var nl = t.IndexOfAny(['\r', '\n']);
        if (nl >= 0) t = t[..nl].TrimEnd();
        return t.Length <= MaxFailLine ? t : t[..(MaxFailLine - 3)] + "...";
    }

    private static string StripLead(string? s) => (s ?? "").TrimStart().TrimStart('*', '_', '#', '`', '>', ' ', '\t');

    /// <summary>The cards whose latest tester verdict in <paramref name="thread"/> is FAIL, in card order.</summary>
    /// <param name="testers">The team's testers, by member name (any case).</param>
    /// <param name="cards">The deliverable's card ids: a named verdict about one of them is recorded on that card.</param>
    public static IReadOnlyList<OutstandingFail> Outstanding(IReadOnlyList<Message> thread, string team, IReadOnlySet<string> testers, IReadOnlySet<long> cards)
    {
        if (testers.Count == 0) return [];
        var ordered = thread.OrderBy(m => m.Seq).ToList();
        var cardOf = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase); // tester -> card of its latest instruction with card
        var latest = new Dictionary<long, (string Verdict, string Tester, string Line, long Seq, long? Told)>();
        var yeses = new List<(long Seq, CloseOverFail Yes)>();
        foreach (var m in ordered)
        {
            if (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
            {
                if (m.Source == MessageTypes.PersonSource && Field(m.Payload, "closeOverFail") is { } yes && CloseOverFail.Read(yes) is { } y)
                    yeses.Add((m.Seq, y));
                var to = m.Type[MessageTypes.InstructionPrefix.Length..];
                if (TesterOf(to, team, testers) is { } tester && Field(m.Payload, "card") is JsonValue c && c.TryGetValue<long>(out var card))
                    cardOf[tester] = card;
            }
            else if (m.Type == MessageTypes.Handback && TesterOf(m.Source, team, testers) is { } tester
                     && cardOf.TryGetValue(tester, out var told) && Field(m.Payload, "delivered") is JsonValue d
                     && d.TryGetValue<string>(out var delivered))
            {
                var named = Named(delivered).Where(n => cards.Contains(n.Card)).ToList();
                if (named.Count != 0)
                {
                    foreach (var n in named) latest[n.Card] = (n.Verdict, m.Source, n.Line, m.Seq, told);
                }
                else if (Of(delivered) is { } verdict)
                {
                    latest[told] = (verdict, m.Source, FirstLine(delivered), m.Seq, told);
                }
            }
        }
        return latest.Where(kv => kv.Value.Verdict == Fail).OrderBy(kv => kv.Key)
            .Select(kv => new OutstandingFail(kv.Key, kv.Value.Tester, kv.Value.Line, kv.Value.Seq,
                yeses.LastOrDefault(y => y.Seq > kv.Value.Seq && y.Yes.Card == kv.Key).Yes, kv.Value.Told))
            .ToList();
    }

    /// <summary>The tester's name when <paramref name="qualified"/> is "team/name" of one of <paramref name="testers"/>.</summary>
    private static string? TesterOf(string qualified, string team, IReadOnlySet<string> testers)
    {
        var slash = qualified.IndexOf('/');
        if (slash <= 0 || !string.Equals(qualified[..slash], team, StringComparison.OrdinalIgnoreCase)) return null;
        var name = qualified[(slash + 1)..];
        return testers.Contains(name) ? name : null;
    }

    private static JsonNode? Field(string payload, string key)
    {
        try { return (JsonNode.Parse(payload) as JsonObject)?[key]; }
        catch (JsonException) { return null; }
    }

    /// <summary>The refusal of deliverable_complete while <paramref name="open"/> (FAILs without the person's yes) is outstanding.</summary>
    public static BusRefusal Refusal(IReadOnlyList<OutstandingFail> open)
    {
        var first = open[0];
        var tester = NameOf(first.Tester);
        var what = open.Count == 1
            ? $"card {first.Card}'s latest test is a FAIL: {tester} handed back \"{first.FailLine}\"{From(first)}"
            : "these cards' latest tests are FAILs: " + string.Join("; ", open.Select(f =>
                $"card {f.Card} ({NameOf(f.Tester)}: \"{f.FailLine}\"{From(f)})"));
        return new BusRefusal("tester_fail",
            $"deliverable completion refused: {what}. A deliverable is not declared complete over a tester's FAIL. Do one of these:\n" +
            $"- fix it and have the tester verify card {first.Card} again (a later PASS clears the FAIL);\n" +
            $"- ask the person with needs_decision, card {first.Card} and kind accept-fail, saying why, e.g. \"{tester} failed card {first.Card} on X; " +
            "I think the criterion is too strict because Y: accept and close?\". When the person picks the yes, declare again;\n" +
            $"- mark card {first.Card} won't-do: needs_decision with card {first.Card}, kind wont-do and the reason. That also needs the person's yes.");
    }

    private static string NameOf(string qualified) => qualified[(qualified.IndexOf('/') + 1)..];

    /// <summary>", from X's hand-back on card M" when the FAIL came from a hand-back on another card; empty otherwise.</summary>
    private static string From(OutstandingFail f) =>
        f.ToldCard is { } told && told != f.Card ? $", from {NameOf(f.Tester)}'s hand-back on card {told}" : "";
}
