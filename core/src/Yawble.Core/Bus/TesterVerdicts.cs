using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Yawble.Core.Teams;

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

/// <summary>
/// A card whose latest tester verdict in the deliverable is FAIL, and the person's yes to close over it (if any).
/// <see cref="FailSeq"/> is the hand-back the FAIL came from; <see cref="ToldCard"/> is the card the tester was told when it
/// handed back (null when it was told none), which differs from <see cref="Card"/> when the FAIL names another card.
/// </summary>
public sealed record OutstandingFail(long Card, string Tester, string FailLine, long FailSeq, CloseOverFail? Yes, long? ToldCard = null);

/// <summary>A verdict line of a hand-back that names its card: "FAIL: card 12 ..." gives (12, FAIL, the line).</summary>
public sealed record NamedVerdict(long Card, string Verdict, string Line);

/// <summary>
/// A verdict as recorded in the deliverable: on <see cref="Card"/>, from <see cref="Tester"/>'s ("team/name") hand-back
/// <see cref="Seq"/>, sent while the tester was told <see cref="ToldCard"/>.
/// </summary>
public sealed record RecordedVerdict(long Card, string Verdict, string Tester, string Line, long Seq, long ToldCard);

/// <summary>A card closed over a FAIL, as the DeliverableCompleted payload's <c>closedOverFail</c> lists it; <see cref="ToldCard"/> is the card of the hand-back the FAIL came from.</summary>
public sealed record FailClosure(long Card, string Tester, string FailLine, string Kind, string? Reason, long? ToldCard = null);

/// <summary>
/// The testers' verdicts in a deliverable, read from their hand-backs.
/// <list type="bullet">
/// <item>A hand-back's verdict (<see cref="Of"/>) is how it starts: PASS or FAIL (any case, after trimming and any leading
///   Markdown such as <c>**</c> or <c>#</c>; PASSED / FAILED count too). Anything else has no verdict.</item>
/// <item>A named verdict (<see cref="Named"/>) is any line that starts that way and names "card N" before any other card
///   number on that line. One hand-back can name several cards.</item>
/// <item>A hand-back counts only when its tester has a told card: the card of the tester's latest instruction in the
///   deliverable (before the hand-back) that carries <c>card</c> (tell's card). With no such instruction it belongs to no card.</item>
/// <item>A tester's verdict belongs to a card that tester was told (<see cref="OfHandback"/>). A verdict line naming a
///   card number ("PASS 1475: ...", "FAIL: card 12 ...") is recorded on the first card it names that the tester was told
///   in the deliverable and that is one of the deliverable's cards (the set the caller passes: the board's cards of the
///   deliverable and the cards told in its thread); a line naming only other cards (the developer's card under test, a
///   card of another deliverable) is recorded on the told card. A tester told several cards that names each gives each
///   its own verdict; a told card the hand-back's lines all give to other told cards gets nothing.</item>
/// <item>A hand-back with no verdict line naming a card number gives its opening verdict to the told card.</item>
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

    private static readonly Regex CardNumber = new(@"\bcard\s*#?\s*(?:([A-Za-z][A-Za-z0-9]{1,9})-)?(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A list marker at the start of a line: "- ", "* ", "+ ", or a number with "." or ")" ("1. ", "2) ").</summary>
    private static readonly Regex ListMarker = new(@"^\s*(?:[-*+]|\d{1,3}[.)])\s+", RegexOptions.CultureInvariant);

    /// <summary>
    /// The verdicts <paramref name="delivered"/> names, in order: each line that starts with PASS/PASSED/FAIL/FAILED (after
    /// one list marker such as "- " or "1. ", then the same leading-Markdown strip as <see cref="Of"/>) and names "card N",
    /// with N the first card number on that line. Line is that line, trimmed and cut like <see cref="FirstLine"/>.
    /// </summary>
    public static IReadOnlyList<NamedVerdict> Named(string? delivered, IReadOnlyCollection<string>? teamKeys = null)
    {
        var found = new List<NamedVerdict>();
        foreach (var raw in (delivered ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (Opening(StripLead(ListMarker.Replace(line, "", 1))) is not { } verdict) continue;
            if (CardsNamed(line, teamKeys).Cast<long?>().FirstOrDefault() is not { } card) continue;
            found.Add(new NamedVerdict(card, verdict, FirstLine(line)));
        }
        return found;
    }

    /// <summary>
    /// The numbers "card N" and "card ENG-N" name on <paramref name="line"/>, in order. With <paramref name="teamKeys"/>, an
    /// identifier of another team's key names a card of that team and is left out; a bare number is always the context's.
    /// </summary>
    private static IEnumerable<long> CardsNamed(string line, IReadOnlyCollection<string>? teamKeys)
    {
        foreach (Match m in CardNumber.Matches(line))
            if ((!m.Groups[1].Success || Ident.Owns(teamKeys, m.Groups[1].Value))
                && long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var card))
                yield return card;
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

    /// <summary>
    /// The card numbers right after the verdict word, ended by ":" or "," or the end of the line: "PASS 1475: ...",
    /// "PASS 1325, 1326: ...", "FAIL #12", "PASS - 7". A count is not a card: "Failed: 0, Passed: 42" (a ":" before the
    /// number), "FAILED: 0 of 14" and "FAIL 4 ScriptDebugNodeTests" (a word after the number) name none.
    /// </summary>
    private static readonly Regex LeadNumber = new(@"^(?:PASSED|FAILED|PASS|FAIL)[\s*_`\-]*#?\s*((?:[A-Za-z][A-Za-z0-9]{1,9}-)?\d+(?:\s*,\s*#?(?:[A-Za-z][A-Za-z0-9]{1,9}-)?\d+)*)[\s*_`]*(?::|,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Digits = new(@"(?:([A-Za-z][A-Za-z0-9]{1,9})-)?(\d+)", RegexOptions.CultureInvariant);

    /// <summary>
    /// Each verdict line of <paramref name="delivered"/> that names a card number, in order: its verdict, the line (cut like
    /// <see cref="FirstLine"/>), the card numbers it names (the numbers right after the verdict word first, then each
    /// "card N" in order), whether it names "card N", and whether it is the hand-back's first verdict line.
    /// </summary>
    private static IEnumerable<(string Verdict, string Line, List<long> Cards, bool NamesCard, bool First)> VerdictLines(string? delivered, IReadOnlyCollection<string>? teamKeys)
    {
        var first = true;
        foreach (var raw in (delivered ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var body = StripLead(ListMarker.Replace(line, "", 1));
            var opening = Opening(body);
            var mids = MidLineVerdicts(line, line.Length - body.Length, opening is not null, teamKeys);
            if (opening is { } verdict)
            {
                var numbers = new List<long>();
                if (LeadNumber.Match(body) is { Success: true } lead)
                    foreach (Match digits in Digits.Matches(lead.Groups[1].Value))
                        if ((!digits.Groups[1].Success || Ident.Owns(teamKeys, digits.Groups[1].Value))
                            && long.TryParse(digits.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && !numbers.Contains(n))
                            numbers.Add(n);
                var namesCard = false;
                foreach (var card in CardsNamed(line, teamKeys))
                {
                    namesCard = true;
                    if (!numbers.Contains(card)) numbers.Add(card);
                }
                if (numbers.Count != 0) yield return (verdict, FirstLine(line), numbers, namesCard, first);
                first = false;
            }
            foreach (var mid in mids)
            {
                yield return (mid.Verdict, mid.Line, mid.Cards, mid.NamesCard, first);
                first = false;
            }
        }
    }

    /// <summary>
    /// A verdict in the middle of a line: an upper-case PASS/PASSED/FAIL/FAILED followed by card numbers ("PASS 2453: ...",
    /// "FAIL 7, 8", "FAIL: card 12", "PASS card #12"), ended by ":" "," ";" ")" a full stop before a space, or the end of the line.
    /// A count ("FAIL: 0", "PASS 4 files", "PASS 1.5") has no card after the word and gives none.
    /// </summary>
    private static readonly Regex MidVerdict = new(@"\b(PASSED|FAILED|PASS|FAIL)\b(?:[\s*_`\-]*(?:card\s*)?#?\s*|\s*:\s*card\s*#?\s*)((?:[A-Za-z][A-Za-z0-9]{1,9}-)?\d+(?:\s*,\s*#?(?:[A-Za-z][A-Za-z0-9]{1,9}-)?\d+)*)[\s*_`]*(?=:|,|;|\)|\.(?:\s|$)|$)", RegexOptions.CultureInvariant);

    /// <summary>
    /// The verdicts a line gives after its start: each <see cref="MidVerdict"/> match past <paramref name="bodyStart"/> (the
    /// opening verdict, when <paramref name="hasOpening"/>, is read by the caller). NamesCard is true when the word "card" is
    /// between the verdict and the numbers; Line is the text from the verdict to the next one, cut like <see cref="FirstLine"/>.
    /// </summary>
    private static List<(string Verdict, string Line, List<long> Cards, bool NamesCard)> MidLineVerdicts(string line, int bodyStart, bool hasOpening, IReadOnlyCollection<string>? teamKeys)
    {
        var found = new List<(string, string, List<long>, bool)>();
        var matches = MidVerdict.Matches(line).Where(m => !(hasOpening && m.Index <= bodyStart)).ToList();
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var numbers = new List<long>();
            foreach (Match digits in Digits.Matches(m.Groups[2].Value))
                if ((!digits.Groups[1].Success || Ident.Owns(teamKeys, digits.Groups[1].Value))
                    && long.TryParse(digits.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && !numbers.Contains(n))
                    numbers.Add(n);
            if (numbers.Count == 0) continue;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : line.Length;
            var verdict = m.Groups[1].Value.StartsWith("PASS", StringComparison.Ordinal) ? Pass : Fail;
            found.Add((verdict, FirstLine(line[m.Index..end]), numbers, m.Value.Contains("card", StringComparison.OrdinalIgnoreCase)));
        }
        return found;
    }
    /// <summary>
    /// The verdicts one tester's hand-back gives. A tester's verdict belongs to a card it was told: each verdict line that
    /// names a card number goes to the first card it names that the tester was told in the deliverable
    /// (<paramref name="toldCards"/>, which holds <paramref name="told"/>) and that is one of the deliverable's
    /// <paramref name="cards"/>; a line naming none of those (the card under test, a card of another deliverable) goes to
    /// <paramref name="told"/>, the card of the tester's latest instruction. A line after the first verdict line that names
    /// no "card N" and leads only with numbers the tester was not told (a test count) gives no verdict. With no such line, the opening verdict goes to
    /// the told card (Line is the first line); otherwise none. One verdict per card, in the order the cards first get one:
    /// a FAIL on a card outweighs a PASS on it in the same hand-back (Line is its first FAIL line). The completion check and
    /// the board both read a hand-back through this.
    /// </summary>
    public static IReadOnlyList<NamedVerdict> OfHandback(string? delivered, long told, IReadOnlySet<long> toldCards, IReadOnlySet<long> cards, IReadOnlyCollection<string>? teamKeys = null)
    {
        var byCard = new List<NamedVerdict>();
        foreach (var (verdict, line, numbers, namesCard, first) in VerdictLines(delivered, teamKeys))
        {
            // A later line led by a number that is no card the tester was told ("- Failed 0, Passed 42") is a count, not a verdict.
            if (!first && !namesCard && !numbers.Any(n => n == told || toldCards.Contains(n))) continue;
            var card = numbers.Where(n => n == told || (toldCards.Contains(n) && cards.Contains(n))).Cast<long?>().FirstOrDefault() ?? told;
            var at = byCard.FindIndex(v => v.Card == card);
            if (at < 0) byCard.Add(new NamedVerdict(card, verdict, line));
            else if (verdict == Fail && byCard[at].Verdict != Fail) byCard[at] = new NamedVerdict(card, verdict, line);
        }
        if (byCard.Count != 0) return byCard;
        return Of(delivered) is { } opening ? [new NamedVerdict(told, opening, FirstLine(delivered!))] : [];
    }

    /// <summary>
    /// The deliverable's card ids: <paramref name="boardCards"/> (the board's cards of the deliverable) plus every card told
    /// in <paramref name="thread"/> with <c>card</c>.
    /// </summary>
    public static IReadOnlySet<long> CardsOf(IEnumerable<long> boardCards, IReadOnlyList<Message> thread)
    {
        var cards = boardCards.ToHashSet();
        foreach (var m in thread)
            if (ToldCardOf(m) is { } card)
                cards.Add(card);
        return cards;
    }

    /// <summary>
    /// The card <paramref name="member"/> of <paramref name="team"/> is told in <paramref name="thread"/>: the card of its
    /// latest instruction there that carries <c>card</c>, as <see cref="Recorded"/> reads it. Null when it was told none.
    /// </summary>
    public static long? ToldCard(IReadOnlyList<Message> thread, string team, string member)
    {
        var type = MessageTypes.InstructionPrefix + team + "/" + member;
        long? told = null;
        foreach (var m in thread.OrderBy(m => m.Seq))
            if (string.Equals(m.Type, type, StringComparison.OrdinalIgnoreCase) && ToldCardOf(m) is { } card)
                told = card;
        return told;
    }

    /// <summary>Every card <paramref name="member"/> of <paramref name="team"/> is told in <paramref name="thread"/> (its instructions that carry <c>card</c>).</summary>
    public static IReadOnlySet<long> ToldCards(IReadOnlyList<Message> thread, string team, string member)
    {
        var type = MessageTypes.InstructionPrefix + team + "/" + member;
        var told = new HashSet<long>();
        foreach (var m in thread)
            if (string.Equals(m.Type, type, StringComparison.OrdinalIgnoreCase) && ToldCardOf(m) is { } card)
                told.Add(card);
        return told;
    }

    /// <summary>The card an instruction carries (tell's <c>card</c>); null for any other message.</summary>
    private static long? ToldCardOf(Message m) =>
        m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)
        && Field(m.Payload, "card") is JsonValue c && c.TryGetValue<long>(out var card) ? card : null;

    /// <summary>
    /// Every verdict the testers' hand-backs in <paramref name="thread"/> give, in order: the card it is recorded on, the
    /// tester ("team/name"), the line, the hand-back's seq and the card the tester was told when it handed back.
    /// </summary>
    /// <param name="testers">The team's testers, by member name (any case).</param>
    /// <param name="cards">The deliverable's card ids (<see cref="CardsOf"/>): a named verdict about one of them is recorded on that card.</param>
    public static IReadOnlyList<RecordedVerdict> Recorded(IReadOnlyList<Message> thread, string team, IReadOnlySet<string> testers, IReadOnlySet<long> cards, IReadOnlyCollection<string>? teamKeys = null)
    {
        var found = new List<RecordedVerdict>();
        if (testers.Count == 0) return found;
        var cardOf = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase); // tester -> card of its latest instruction with card
        var toldOf = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase); // tester -> every card it was told
        foreach (var m in thread.OrderBy(m => m.Seq))
        {
            if (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
            {
                var to = m.Type[MessageTypes.InstructionPrefix.Length..];
                if (TesterOf(to, team, testers) is { } tester && Field(m.Payload, "card") is JsonValue c && c.TryGetValue<long>(out var card))
                {
                    cardOf[tester] = card;
                    if (!toldOf.TryGetValue(tester, out var set)) toldOf[tester] = set = [];
                    set.Add(card);
                }
            }
            else if (m.Type == MessageTypes.Handback && TesterOf(m.Source, team, testers) is { } tester
                     && cardOf.TryGetValue(tester, out var told) && Field(m.Payload, "delivered") is JsonValue d
                     && d.TryGetValue<string>(out var delivered))
            {
                foreach (var v in OfHandback(delivered, told, toldOf[tester], cards, teamKeys))
                    found.Add(new RecordedVerdict(v.Card, v.Verdict, m.Source, v.Line, m.Seq, told));
            }
        }
        return found;
    }

    /// <summary>The cards whose latest tester verdict in <paramref name="thread"/> is FAIL, in card order.</summary>
    /// <param name="testers">The team's testers, by member name (any case).</param>
    /// <param name="cards">The deliverable's card ids (<see cref="CardsOf"/>): a named verdict about one of them is recorded on that card.</param>
    public static IReadOnlyList<OutstandingFail> Outstanding(IReadOnlyList<Message> thread, string team, IReadOnlySet<string> testers, IReadOnlySet<long> cards, IReadOnlyCollection<string>? teamKeys = null)
    {
        var latest = new Dictionary<long, RecordedVerdict>();
        foreach (var v in Recorded(thread, team, testers, cards, teamKeys)) latest[v.Card] = v;
        var yeses = new List<(long Seq, CloseOverFail Yes)>();
        foreach (var m in thread.OrderBy(m => m.Seq))
            if (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal) && m.Source == MessageTypes.PersonSource
                && Field(m.Payload, "closeOverFail") is { } yes && CloseOverFail.Read(yes) is { } y)
                yeses.Add((m.Seq, y));
        return latest.Values.Where(v => v.Verdict == Fail).OrderBy(v => v.Card)
            .Select(v => new OutstandingFail(v.Card, v.Tester, v.Line, v.Seq,
                yeses.LastOrDefault(y => y.Seq > v.Seq && y.Yes.Card == v.Card).Yes, v.ToldCard))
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
    public static BusRefusal Refusal(IReadOnlyList<OutstandingFail> open, IReadOnlyCollection<string>? teamKeys = null)
    {
        string C(long n) => Ident.Show(teamKeys, IdentKind.Card, n);
        var first = open[0];
        var tester = NameOf(first.Tester);
        var what = open.Count == 1
            ? $"card {C(first.Card)}'s latest test is a FAIL: {tester} handed back \"{first.FailLine}\"{From(first, teamKeys)}"
            : "these cards' latest tests are FAILs: " + string.Join("; ", open.Select(f =>
                $"card {C(f.Card)} ({NameOf(f.Tester)}: \"{f.FailLine}\"{From(f, teamKeys)})"));
        return new BusRefusal("tester_fail",
            $"deliverable completion refused: {what}. A deliverable is not declared complete over a tester's FAIL. Do one of these:\n" +
            $"- fix it and have the tester verify card {C(first.Card)} again (a later PASS clears the FAIL);\n" +
            $"- ask the person with needs_decision, card {C(first.Card)} and kind accept-fail, saying why, e.g. \"{tester} failed card {C(first.Card)} on X; " +
            "I think the criterion is too strict because Y: accept and close?\". When the person picks the yes, declare again;\n" +
            $"- mark card {C(first.Card)} won't-do: needs_decision with card {C(first.Card)}, kind wont-do and the reason. That also needs the person's yes.");
    }

    private static string NameOf(string qualified) => qualified[(qualified.IndexOf('/') + 1)..];

    /// <summary>", from X's hand-back on card M" when the FAIL came from a hand-back on another card; empty otherwise.</summary>
    private static string From(OutstandingFail f, IReadOnlyCollection<string>? teamKeys) =>
        f.ToldCard is { } told && told != f.Card ? $", from {NameOf(f.Tester)}'s hand-back on card {Ident.Show(teamKeys, IdentKind.Card, told)}" : "";
}
